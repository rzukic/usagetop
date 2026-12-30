using System.Globalization;
using System.Text.RegularExpressions;
using AiUsage.Data;

namespace AiUsage.Server;

/// <summary>
/// One cycle of a plan's window. <see cref="Used"/>, <see cref="Room"/> and
/// <see cref="Given"/> are in percent of a full window: what went, what could have,
/// and what the cycle gave against a plain one, so refills and offers count, and an
/// offer only from when it began. All three are readings and dates, never an
/// estimate from the logs. The money and the tokens are what went, null when nothing
/// tells; the guessed part is work the limit saw and no machine reported. The share
/// is how much of what was given went. The most is what all of it would have come to
/// at the rate it went at; null for a cycle seen from the middle only. The size is
/// what it gave next to a plain cycle of the plan the account is on now.
/// </summary>
public sealed record SpendPeriod(
    DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Due, bool Open,
    double Used, double Room, double Given,
    double? Money, double MoneyGuess,
    double? Tokens, double TokensGuess,
    double Share, double? MoneyMax, double? TokensMax, string? Plan, double Size);

/// <summary>A plan an account was on, until the next one, and its price a month: the one paid, or the usual one.</summary>
public sealed record SpendPlan(DateTimeOffset Since, string Name, double? Monthly, bool Listed, string Currency = "EUR", double? MonthlyUsd = null);

/// <summary>What an account went through on one day.</summary>
public sealed record SpendDay(double Money, double Tokens, double MoneyGuess, double TokensGuess);

/// <summary>
/// What one full limit of a plan comes to. It depends on the model, so it is that of
/// the one that did most of the work lately, learnt from the days nearly all its own;
/// where none did, it is what the account's own mix came to. The models are the ones
/// it stands for, the factor is the offer running at the time, already in the amounts.
/// </summary>
public sealed record SpendLimit(double Money, double? Tokens, bool Month, IReadOnlyList<string> Models, double Factor);

public sealed record SpendAccount(
    string Key, string Provider, string Name, string? Plan, bool Active,
    IReadOnlyList<SpendPlan> Plans, SpendLimit? Full,
    DateTimeOffset? First, DateTimeOffset? Last,
    IReadOnlyList<SpendPeriod> Periods,
    IReadOnlyDictionary<string, SpendDay> Days,
    IReadOnlyDictionary<string, Dictionary<string, (double Money, double Tokens)>> Models,
    IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> Stops,
    IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> Gaps);

/// <summary>
/// What every plan was used for against what it would have allowed. The provider
/// says how many percent of a limit went, on every device; the machines (and
/// ChatGPT itself) say how many tokens that was. One over the other is what a
/// percent was worth at the time, and a hundred of those is the limit.
/// </summary>
public static partial class Spend
{
    /// <summary>What a plan is sold for a month in euros, tax included, where the account does not say what it pays.
    /// Muse and Kimi are their dollar prices without tax.</summary>
    private static readonly Dictionary<string, (double Amount, string Currency)> ListPrices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude|pro"] = (21.42, "EUR"), ["claude|max"] = (107.10, "EUR"), ["claude|max 5x"] = (107.10, "EUR"),
        ["claude|max 20x"] = (214.20, "EUR"), ["claude|ultra"] = (214.20, "EUR"),
        ["chatgpt|plus"] = (23, "EUR"), ["chatgpt|pro"] = (229, "EUR"),
        ["antigravity|google ai pro"] = (21.99, "EUR"), ["antigravity|google ai ultra"] = (99.99, "EUR"),
        ["muse|everyday"] = (5, "USD"), ["muse|high"] = (15, "USD"), ["muse|power"] = (50, "USD"), ["muse|maximum"] = (200, "USD"),
        ["kimi|plus"] = (19, "USD"), ["kimi|pro"] = (39, "USD"), ["kimi|max"] = (99, "USD"), ["kimi|ultra"] = (199, "USD"),
        ["mistral|pro"] = (17.84, "EUR"), ["mistral|education"] = (7.13, "EUR"),
    };

    /// <summary>Times a provider gave more than the plan has. A percent is worth that much more then.</summary>
    private static readonly (string Provider, DateTimeOffset From, DateTimeOffset To, double Factor)[] Offers =
    [
        ("claude", new(2026, 12, 21, 19, 0, 0, TimeSpan.Zero), new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero), 2),
    ];

    /// <summary>The same reset, told a few minutes apart.</summary>
    private static readonly TimeSpan Drift = TimeSpan.FromMinutes(12);

    /// <summary>Around an early refill a provider's servers disagree for a while about which cycle it is.</summary>
    private static readonly TimeSpan Flicker = TimeSpan.FromMinutes(20);

    private static readonly TimeSpan Blind = TimeSpan.FromHours(3);

    /// <summary>A plan's own window ("7d", "Weekly", "Monthly", "Vibe"), not one for a single model or an API credit.</summary>
    [GeneratedRegex(@"^(\d+d|weekly|monthly|vibe)$", RegexOptions.IgnoreCase)]
    private static partial Regex PlanWindow();

    [GeneratedRegex(@"^\d+[mh]$", RegexOptions.IgnoreCase)]
    private static partial Regex ShortWindow();

    private readonly record struct Drop(DateTimeOffset At, double Used);

    private sealed class Window(Reading first)
    {
        public DateTimeOffset Start = first.At, End = first.At, Last = first.At, Due = first.ResetAt!.Value;
        public DateTimeOffset? EmptyAt = first.Percent < 0.5f ? first.At : null;
        public readonly double From = first.Percent;
        public double Low = first.Percent;
        public readonly List<Drop> Drops = [];
    }

    private sealed class Period
    {
        public DateTimeOffset Start, End, Due;
        public double Used, Left;
        public readonly List<Drop> Drops = [];
        public double Room => Used + Left;
    }

    private sealed class Track
    {
        public required string Key, Provider, Label;
        public required IReadOnlyList<Reading> Readings;
        public required List<Period> Periods;
        public readonly Dictionary<string, double> UsedOn = [];
        public readonly Dictionary<string, (double Money, double Tokens)> Logged = [];
        public readonly Dictionary<string, (double Money, double Tokens)> Machine = [];
        public readonly Dictionary<string, Dictionary<string, (double Money, double Tokens)>> Models = []; // by model, then day
        public IReadOnlyList<(string Day, string Plan)> Plans = []; // from which day on
        public string? PlanOn(string day) => Plans.Count == 0 ? null
            : Plans.LastOrDefault(plan => string.CompareOrdinal(plan.Day, day) <= 0) is { Plan: { } plan } ? plan : Plans[0].Plan;
        public bool Whole; // the provider counted the tokens itself, so no machine can be missing
        public IReadOnlySet<string> Told = new HashSet<string>(); // the days it did so model by model, as they went
    }

    public static IReadOnlyList<SpendAccount> Of(Store store, Snapshot? snapshot, DateTimeOffset now, TimeZoneInfo zone)
    {
        string DayOf(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var tracks = new List<Track>();
        var windows = store.SeriesKeys(DateTimeOffset.MinValue).ToLookup(pair => pair.Provider, pair => pair.Window);
        foreach (var account in windows)
        {
            if (Account.Parse(account.Key) is not { } parsed) continue;
            var label = account.FirstOrDefault(name => PlanWindow().IsMatch(name.Trim()));
            if (label == null) continue;
            var readings = store.Series(account.Key, label, DateTimeOffset.MinValue);
            var track = new Track
            {
                Key = account.Key, Provider = ProviderCatalog.Of(parsed.Provider).Key, Label = label,
                Readings = readings, Periods = PeriodsOf(WindowsOf(readings)),
                Plans = store.Plans(account.Key).Select(plan => (DayOf(plan.Since), plan.Plan)).ToList(),
            };
            foreach (var drop in track.Periods.SelectMany(period => period.Drops))
            {
                var day = DayOf(drop.At);
                track.UsedOn[day] = track.UsedOn.GetValueOrDefault(day) + drop.Used;
            }
            tracks.Add(track);
        }

        Share(store, tracks);

        var usages = (snapshot?.Usages ?? []).ToDictionary(usage => usage.AccountKey, StringComparer.Ordinal);
        var result = new List<SpendAccount>();
        foreach (var group in tracks.GroupBy(track => track.Provider))
        {
            // A percent of one plan is not a percent of another, so each is learnt from its own days.
            var its = group.ToList();
            var pooled = WorthOf(its);
            var worths = its.SelectMany(track => track.Plans).Select(plan => plan.Plan).Distinct()
                .ToDictionary(plan => plan, plan => WorthOf(its, (track, day) => track.PlanOn(day) == plan) ?? pooled);
            Worth? On(string? plan) => plan == null ? pooled : worths.GetValueOrDefault(plan, pooled);
            var models = ModelsOf(store, group.Key);
            foreach (var track in group) result.Add(AccountOf(store, track, day => On(track.PlanOn(day)),
                pooled is { } any ? (from, to) => MixOf(track, its, On(track.PlanOn(to)) ?? any, models, from, to) : null,
                models.Keys.Where(day => models[day].Values.Sum() > 1).Max(StringComparer.Ordinal), usages, windows[track.Key], now, zone, DayOf));
        }

        return result
            .OrderByDescending(account => account.Active)
            .ThenBy(account => Account.Parse(account.Key) is { } parsed ? (int)parsed.Provider : int.MaxValue)
            .ThenBy(account => account.Key, StringComparer.Ordinal)
            .ToList();
    }

    // ---- What went, from the limit ------------------------------------------

    /// <summary>The readings that say something: no stand-ins, and no brief swap into another cycle and back.</summary>
    private static List<Reading> Clean(IReadOnlyList<Reading> readings)
    {
        static bool Same(Reading a, Reading b) =>
            (a.ResetAt!.Value - b.ResetAt!.Value).Duration() < Drift || (a.Percent > 99.4f && b.Percent > 99.4f);

        var all = readings.Where(reading => !reading.Stale && reading.ResetAt != null).ToList();
        var kept = new List<Reading>(all.Count);
        for (var i = 0; i < all.Count; i++)
        {
            if (kept.Count > 0 && kept[^1] is var last && last.Percent < 99f
                && (!Same(all[i], last) || all[i].Percent > last.Percent + 3f))
            {
                var back = i + 1;
                while (back < all.Count && all[back].At - all[i].At < Flicker
                    && !(Same(all[back], last) && Math.Abs(all[back].Percent - last.Percent) < 3f)) back++;
                if (back < all.Count && all[back].At - all[i].At < Flicker)
                {
                    i = back - 1;
                    continue;
                }
            }
            kept.Add(all[i]);
        }
        return kept;
    }

    /// <summary>
    /// The runs of readings between refills. What went is how far the level fell
    /// below the lowest seen, never the sum of its falls: some providers waver.
    /// </summary>
    private static List<Window> WindowsOf(IReadOnlyList<Reading> readings)
    {
        var windows = new List<Window>();
        Window? current = null;
        foreach (var reading in Clean(readings))
        {
            // An unused window has no fixed reset yet: it moves along until the first use.
            var same = current != null && ((reading.ResetAt!.Value - current.Due).Duration() < Drift || current.Low > 99.4);
            if (current == null || !same || reading.Percent > current.Low + 3)
            {
                if (current != null) current.End = reading.At;
                windows.Add(current = new Window(reading));
            }

            current.Due = reading.ResetAt!.Value;
            if (reading.Percent < current.Low - 0.05)
            {
                current.Drops.Add(new Drop(reading.At, current.Low - reading.Percent));
                current.Low = reading.Percent;
            }
            if (reading.Percent < 0.5f) current.EmptyAt ??= reading.At;
            current.Last = current.End = reading.At;
        }
        return windows.Where(window => window.Drops.Count > 0 || window.Low < 99).ToList();
    }

    /// <summary>Windows with the same reset are one cycle that was topped up on the way.</summary>
    private static List<Period> PeriodsOf(IReadOnlyList<Window> windows)
    {
        var periods = new List<Period>();
        foreach (var window in windows)
        {
            if (periods.Count == 0 || (periods[^1].Due - window.Due).Duration() >= Drift || window.Start >= periods[^1].Due)
            {
                periods.Add(new Period { Start = window.Start });
            }

            var period = periods[^1];
            period.End = window.End;
            period.Due = window.Due;
            period.Left = window.Low;
            period.Used += window.From - window.Low;
            period.Drops.AddRange(window.Drops);
        }
        return periods.Where(period => period.Used > 0 || period.End - period.Start > TimeSpan.FromDays(1)).ToList();
    }

    // ---- What that was, from the machines -------------------------------------

    /// <summary>
    /// Hands each day's work to the accounts of its provider, by how much of each
    /// one's limit went that day: a machine knows which provider it asked, not
    /// which of two subscriptions paid.
    /// </summary>
    private static void Share(Store store, IReadOnlyList<Track> tracks)
    {
        var work = store.Work()
            .GroupBy(pair => (pair.Row.Provider, pair.Row.Day))
            .ToDictionary(group => group.Key, group => (
                Money: group.Sum(pair => pair.Row.Usd ?? 0),
                Tokens: (double)group.Sum(pair => pair.Row.Tokens)));
        var counted = store.AccountTokens().ToLookup(row => row.Account);

        foreach (var track in tracks.Where(track => counted.Contains(track.Key)))
        {
            // The provider's own count is all of it; the machines only say what a token cost.
            track.Whole = true;
            var own = work.Where(pair => pair.Key.Provider == track.Provider && pair.Value.Tokens > 0)
                .Select(pair => (Day: Date(pair.Key.Day), pair.Value)).ToList();
            double? Rate(IEnumerable<(DateOnly Day, (double Money, double Tokens) Value)> days)
            {
                var (money, tokens) = days.Aggregate((0.0, 0.0), (sum, day) => (sum.Item1 + day.Value.Money, sum.Item2 + day.Value.Tokens));
                return tokens >= 2e7 && money > 0 ? money / tokens : null;
            }
            // Before the logs it is their usual price, after them that of their last weeks.
            var last = own.Count > 0 ? own.Max(day => day.Day.DayNumber) : 0;
            var usual = Rate(own);
            var latest = Rate(own.Where(day => last - day.Day.DayNumber <= 14));
            foreach (var row in counted[track.Key])
            {
                var day = Date(row.Day);
                var rate = Rate(own.Where(other => Math.Abs(other.Day.DayNumber - day.DayNumber) <= 4)) ?? (day.DayNumber > last ? latest : null) ?? usual ?? 0;
                // What the machines saw of that day has its own price; only the rest takes the usual one.
                var seen = work.GetValueOrDefault((track.Provider, row.Day));
                var part = Math.Min(seen.Tokens, row.Tokens);
                track.Logged[row.Day] = ((part > 0 && seen.Money > 0 ? part * seen.Money / seen.Tokens : part * rate) + (row.Tokens - part) * rate, row.Tokens);
            }
        }

        var told = store.Work().Where(pair => pair.Machine.StartsWith("account:", StringComparison.Ordinal))
            .ToLookup(pair => pair.Machine["account:".Length..], pair => pair.Row.Day);
        foreach (var track in tracks) track.Told = told[track.Key].ToHashSet();

        var models = store.Work().ToLookup(pair => (pair.Row.Provider, pair.Row.Day), pair => pair.Row);
        foreach (var ((provider, day), (money, tokens)) in work)
        {
            // Where the provider counts for itself, the machines still say which models it was.
            var counts = tracks.Where(track => track.Provider == provider && !track.Whole).ToList();
            var takers = counts.Count > 0 ? counts : tracks.Where(track => track.Provider == provider).ToList();
            if (takers.Count == 0) continue;
            var used = takers.Sum(track => track.UsedOn.GetValueOrDefault(day));
            foreach (var track in takers)
            {
                var part = used > 0 ? track.UsedOn.GetValueOrDefault(day) / used : track == takers[0] ? 1 : 0;
                if (part <= 0) continue;
                track.Machine[day] = (money * part, tokens * part);
                if (!track.Whole) track.Logged[day] = (money * part, tokens * part);
                foreach (var model in models[(provider, day)].GroupBy(row => row.Model.Split('[')[0]))
                {
                    if (!track.Models.TryGetValue(model.Key, out var its)) track.Models[model.Key] = its = [];
                    its[day] = (model.Sum(row => row.Usd ?? 0) * part, model.Sum(row => (double)row.Tokens) * part);
                }
            }
        }
    }

    private static DateOnly Date(string day) => DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>What one percent is worth, and below what a day's work must be missing a machine.</summary>
    private readonly record struct Worth(double Money, double Tokens, double Least);

    private static double Factor(string provider, string day) =>
        Factor(provider, new DateTimeOffset(Date(day).ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero));

    private static double Factor(string provider, DateTimeOffset at) =>
        Offers.Where(offer => offer.Provider == provider && at >= offer.From && at < offer.To)
            .Select(offer => offer.Factor).FirstOrDefault(1);

    /// <summary>Learnt from the days where the machines account for what the limit lost.</summary>
    private static Worth? WorthOf(IReadOnlyList<Track> tracks, Func<Track, string, bool>? only = null, int fewest = 1)
    {
        var days = tracks.SelectMany(track => track.UsedOn.Where(day => only == null || only(track, day.Key))
                .Select(day => (day.Key, Used: day.Value, Got: track.Logged.GetValueOrDefault(day.Key))))
            .GroupBy(day => day.Key)
            .Select(day => (Factor: Factor(tracks[0].Provider, day.Key), Used: day.Sum(d => d.Used), Money: day.Sum(d => d.Got.Money), Tokens: day.Sum(d => d.Got.Tokens)))
            .Where(day => day.Used >= 3 && day.Tokens > 0)
            .Select(day => day with { Used = day.Used * day.Factor })
            .OrderBy(day => day.Tokens / day.Used)
            .ToList();
        if (days.Count < fewest) return null;

        // The middle one by weight, so a run of half-seen days does not drag it down.
        var half = days.Sum(day => day.Used) / 2;
        var middle = days[^1].Tokens / days[^1].Used;
        foreach (var day in days)
        {
            if ((half -= day.Used) > 0) continue;
            middle = day.Tokens / day.Used;
            break;
        }

        var least = middle * 0.3;
        var good = days.Where(day => day.Tokens / day.Used >= least).ToList();
        if (good.Count < fewest) return null;
        var used = good.Sum(day => day.Used);
        return new Worth(good.Sum(day => day.Money) / used, good.Sum(day => day.Tokens) / used, least);
    }

    /// <summary>A provider's work of a day by model, in money.</summary>
    private static Dictionary<string, Dictionary<string, double>> ModelsOf(Store store, string provider) =>
        store.Work().Select(pair => pair.Row).Where(row => row.Provider == provider && row.Usd > 0)
            .GroupBy(row => row.Day)
            .ToDictionary(day => day.Key, day => day
                // The same model from a second folder of logs carries a mark for it.
                .GroupBy(row => row.Model.Split('[')[0])
                .ToDictionary(model => model.Key, model => model.Sum(row => row.Usd ?? 0)));

    /// <summary>
    /// What a percent was worth to an account over some days. When one model did most
    /// of the work, it is learnt from the days that were its own, on any account; else
    /// it is what the account's own mix came to. Never from those days alone: that
    /// would say more about gaps in the logs than about the plan.
    /// </summary>
    private static (Worth Worth, IReadOnlyList<string> Models) MixOf(
        Track track, IReadOnlyList<Track> tracks, Worth all, Dictionary<string, Dictionary<string, double>> models, string from, string to)
    {
        var parts = models.Where(day => string.CompareOrdinal(day.Key, from) >= 0 && string.CompareOrdinal(day.Key, to) <= 0)
            .SelectMany(day => day.Value).GroupBy(part => part.Key)
            .Select(part => (Model: part.Key, Money: part.Sum(day => day.Value)))
            .OrderByDescending(part => part.Money).ToList();
        var most = parts.Sum(part => part.Money);
        var plan = track.PlanOn(to);
        if (parts.Count > 0 && parts[0].Money >= 0.6 * most && WorthOf(tracks,
            (other, day) => other.PlanOn(day) == plan && models.TryGetValue(day, out var own) && own.GetValueOrDefault(parts[0].Model) >= 0.8 * own.Values.Sum(), fewest: 3) is { } worth)
        {
            return (worth, [parts[0].Model]);
        }
        return (WorthOf([track], (_, day) => track.PlanOn(day) == plan, fewest: 3) ?? all, parts.Where(part => part.Money >= 0.25 * most).Select(part => part.Model).ToList());
    }

    // ---- One account ------------------------------------------------------------

    private static SpendAccount AccountOf(
        Store store, Track track, Func<string, Worth?> worthOn, Func<string, string, (Worth Worth, IReadOnlyList<string> Models)>? mix, string? logged, IReadOnlyDictionary<string, ProviderUsage> usages,
        IEnumerable<string> labels, DateTimeOffset now, TimeZoneInfo zone, Func<DateTimeOffset, string> dayOf)
    {
        usages.TryGetValue(track.Key, out var usage);
        var parsed = Account.Parse(track.Key)!.Value;
        var plan = usage?.Plan ?? store.Plan(track.Key);
        var plans = store.Plans(track.Key).Select(on =>
        {
            var paid = store.Paid(track.Key, on.Plan);
            var (monthly, currency) = paid is { } exact ? ((double?)exact, "EUR")
                : ListPrices.TryGetValue($"{track.Provider}|{on.Plan}", out var usual) ? ((double?)usual.Amount, usual.Currency)
                : ((double?)null, "EUR");
            var monthlyUsd = monthly is { } amount && store.Rate(currency) is { } fx ? amount * fx : (double?)null;
            return new SpendPlan(on.Since, on.Plan, monthly, paid == null, currency, monthlyUsd);
        }).ToList();
        // Everything is in dollars, so that it adds up; without a rate the percentages stand alone.
        var budgets = store.Budgets(track.Key, track.Label);
        budgets = budgets.Count > 0 && store.Rate(budgets[^1].Currency) is { } rate
            ? budgets.Select(budget => budget with { Amount = budget.Amount * rate }).ToList() : [];
        // The provider's day may end later than this one, and its count comes in behind that.
        var settled = dayOf(now.AddHours(-6));

        // Once nothing is reported any more, the last weeks that were say best what a percent is worth.
        var since = logged == null || mix == null ? null
            : (Worth?)mix(Date(logged).AddDays(-14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), logged).Worth;

        var days = new Dictionary<string, SpendDay>();
        foreach (var day in track.Logged.Keys.Union(track.UsedOn.Keys).Union(track.Machine.Keys))
        {
            var got = track.Logged.GetValueOrDefault(day);
            var unsettled = string.CompareOrdinal(day, settled) >= 0;
            // While the provider's own daily total is still catching up, machine logs already give a floor.
            var fromMachine = false;
            if (track.Whole && unsettled && track.Machine.TryGetValue(day, out var machine) && machine.Tokens > got.Tokens)
            {
                got = machine;
                fromMachine = true;
            }
            var used = track.UsedOn.GetValueOrDefault(day);
            double money = 0, tokens = 0;
            // The provider's own count is complete, except that it runs behind on the day still going.
            if (worthOn(day) is { } known && used >= 1 && !track.Told.Contains(day) && (!track.Whole || unsettled))
            {
                var factor = Factor(track.Provider, day);
                var percent = track.Whole && mix != null
                    ? mix(track.Models.Values.Any(byDay => byDay.ContainsKey(day)) ? day : Date(day).AddDays(-14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), day).Worth
                    : !track.Whole && string.CompareOrdinal(day, logged) > 0 && track.PlanOn(day) == track.PlanOn(logged!) ? since ?? known : known;
                var threshold = track.Whole && !fromMachine ? percent.Tokens : percent.Least;
                if (got.Tokens / used < threshold * factor)
                {
                    money = Math.Max(0, used * percent.Money * factor - got.Money);
                    tokens = Math.Max(0, used * percent.Tokens * factor - got.Tokens);
                }
            }
            if (got.Tokens > 0 || tokens > 0) days[day] = new SpendDay(got.Money, got.Tokens, money, tokens);
        }

        // Told in money by the provider; a cycle from before that was kept is taken as the nearest one that was.
        double BudgetOf(Period period) => budgets.MinBy(budget => (budget.ResetAt - period.Due).Duration()).Amount;
        if (budgets.Count > 0)
        {
            // The budget is the money; what was reported beside it only adds the tokens.
            var first = track.Readings.Count > 0 ? dayOf(track.Readings[0].At) : "";
            foreach (var (day, spent) in days.Where(day => string.CompareOrdinal(day.Key, first) >= 0).ToList())
            {
                days[day] = spent with { Money = 0, MoneyGuess = 0 };
            }
            foreach (var period in track.Periods)
            {
                foreach (var part in period.Drops.GroupBy(drop => dayOf(drop.At)))
                {
                    var before = days.GetValueOrDefault(part.Key) ?? new SpendDay(0, 0, 0, 0);
                    days[part.Key] = before with { Money = before.Money + BudgetOf(period) * part.Sum(drop => drop.Used) / 100 };
                }
            }
        }

        var periods = track.Periods.Select(period =>
        {
            // One that was refilled early is over, however late it was due.
            var open = period == track.Periods[^1] && period.Due > now && period.End > now - Blind;
            // What was gone before the first reading, what went since, and what was left, each at its own time.
            var before = Math.Max(0, 100 - period.Room) * Factor(track.Provider, period.Start);
            var gone = period.Drops.Sum(drop => drop.Used * Factor(track.Provider, drop.At));
            var given = before + gone + period.Left * Factor(track.Provider, period.End);
            var share = given > 0 ? (before + gone) / given * 100 : 0;
            var seen = before < 15;
            // Its end is where the next one was first seen, which can be on the next plan.
            var late = dayOf(period.Drops.Count > 0 ? period.Drops[^1].At : period.Start);
            var its = track.PlanOn(late);
            // Another plan's cycle is as much larger or smaller as a percent of it was worth.
            var size = its != track.PlanOn(dayOf(now)) && worthOn(late) is { Tokens: > 0 } then && worthOn(dayOf(now)) is { Tokens: > 0 } today
                ? given * then.Tokens / today.Tokens : given;
            if (mix == null)
            {
                return new SpendPeriod(period.Start, period.End, period.Due, open, period.Used, period.Room, given,
                    budgets.Count > 0 ? BudgetOf(period) * period.Used / 100 : null, 0, null, 0,
                    share, budgets.Count > 0 && seen ? BudgetOf(period) * given / 100 : null, null, its, size);
            }

            double money = 0, tokens = 0, moneyGuess = 0, tokensGuess = 0;
            foreach (var part in period.Drops.GroupBy(drop => dayOf(drop.At)))
            {
                var of = part.Sum(drop => drop.Used) / track.UsedOn[part.Key];
                if (days.GetValueOrDefault(part.Key) is { } day)
                {
                    money += day.Money * of;
                    tokens += day.Tokens * of;
                    moneyGuess += day.MoneyGuess * of;
                    tokensGuess += day.TokensGuess * of;
                }
            }
            money += moneyGuess;
            tokens += tokensGuess;
            // All of it could have gone, however soon the next refill came. The limit is the same every time, so every
            // cycle of a model has the one value; only where more went than that, or all of it, does its own say better.
            var usual = mix(dayOf(period.Start), late).Worth;
            double Full(double went, double percent) =>
                gone > 0 && (share > 99.4 || went > percent * given) ? went / gone * given : percent * given;
            return new SpendPeriod(period.Start, period.End, period.Due, open, period.Used, period.Room, given,
                budgets.Count > 0 ? BudgetOf(period) * period.Used / 100 : money, moneyGuess, tokens, tokensGuess,
                share, !seen ? null : budgets.Count > 0 ? BudgetOf(period) * given / 100 : Full(money, usual.Money), seen ? Full(tokens, usual.Tokens) : null, its, size);
        }).ToList();

        SpendLimit? limit = null;
        var month = track.Periods.Any(period => period.Due - period.Start > TimeSpan.FromDays(10));
        if (mix != null && track.Readings.Count > 0)
        {
            var end = dayOf(track.Readings[^1].At);
            var to = logged != null && string.CompareOrdinal(logged, end) < 0 ? logged : end;
            var ((money, tokens, _), names) = mix(Date(to).AddDays(-14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to);
            var factor = Factor(track.Provider, track.Readings[^1].At);
            limit = new SpendLimit(money * 100 * factor, tokens * 100 * factor, month, names, factor);
        }
        if (budgets.Count > 0) limit = new SpendLimit(budgets[^1].Amount, limit?.Tokens, month, limit?.Models ?? [], 1);

        var fresh = track.Readings.Where(reading => !reading.Stale).ToList();
        var gaps = new List<(DateTimeOffset, DateTimeOffset)>();
        for (var i = 1; i < fresh.Count; i++)
        {
            if (fresh[i].At - fresh[i - 1].At > Blind) gaps.Add((fresh[i - 1].At, fresh[i].At));
        }

        return new SpendAccount(
            track.Key, track.Provider,
            usage?.DisplayName ?? Account.DisplayNameOf(parsed.Provider, parsed.Slot.Length == 0 ? null : parsed.Slot),
            plan, usage != null,
            plans, limit,
            track.Readings.Count > 0 ? track.Readings[0].At : null,
            track.Readings.Count > 0 ? track.Readings[^1].At : null,
            periods, days, track.Models, StopsOf(store, track, labels), gaps);
    }

    /// <summary>When the account was at a limit, its short window's or the plan's own, until that reset.</summary>
    private static List<(DateTimeOffset, DateTimeOffset)> StopsOf(Store store, Track track, IEnumerable<string> labels)
    {
        var spans = labels
            .Where(label => label == track.Label || ShortWindow().IsMatch(label.Trim()))
            .SelectMany(label => WindowsOf(label == track.Label ? track.Readings : store.Series(track.Key, label, DateTimeOffset.MinValue)))
            .Where(window => window.EmptyAt != null)
            .Select(window => (From: window.EmptyAt!.Value, To: window.End < window.Due ? window.End : window.Due))
            .Where(span => span.To > span.From)
            .OrderBy(span => span.From);

        var merged = new List<(DateTimeOffset From, DateTimeOffset To)>();
        foreach (var span in spans)
        {
            if (merged.Count > 0 && span.From <= merged[^1].To)
            {
                if (span.To > merged[^1].To) merged[^1] = (merged[^1].From, span.To);
            }
            else merged.Add(span);
        }
        return merged;
    }
}
