using System.Text.Json;
using AiUsage.Data;

namespace AiUsage.Server.Tests;

public class SpendTests
{
    private static readonly DateTimeOffset Reset = Clock.Minutes(7 * 24 * 60);

    private static void Read(Store store, double minute, params (string Account, float Left, DateTimeOffset Reset)[] readings)
    {
        var usages = readings.Select(reading =>
        {
            var (provider, slot) = Account.Parse(reading.Account)!.Value;
            var label = provider == ProviderId.Mistral ? "Vibe" : "7d";
            return Make.Ok(provider, new UsageWindow(label, reading.Left, reading.Reset)) with { Slot = slot };
        }).ToArray();
        store.Record(Make.Snapshot(Clock.Minutes(minute), usages), readings.Select(reading => reading.Account).ToList());
    }

    private static string Day(double minute) => Clock.Minutes(minute).ToString("yyyy-MM-dd");

    private static WorkRow Work(double minute, long tokens, double? usd, string provider = "claude") =>
        new(Day(minute), provider, "model", tokens, 0, 0, 0, 0, usd);

    private static IReadOnlyList<SpendAccount> Of(Store store, double minute) =>
        Spend.Of(store, null, Clock.Minutes(minute), TimeZoneInfo.Utc);

    [Fact]
    public void The_limit_is_what_went_scaled_up_by_the_percent_it_took()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("claude", 100f, Reset));
        Read(store, 60, ("claude", 75f, Reset));
        store.RecordWork("Mac", [Work(60, 1_000_000, 50)], Clock.T0);

        var period = Assert.Single(Assert.Single(Of(store, 61)).Periods);
        Assert.Equal((25, 100), (period.Used, period.Room));
        Assert.Equal((50, 100), (period.Money!.Value, period.Given));
        Assert.Equal(1_000_000, period.Tokens!.Value);
        Assert.True(period.Open);
    }

    [Fact]
    public void A_level_that_wavers_is_not_spent_twice()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        foreach (var (minute, left) in new[] { (0, 100f), (30, 75.1f), (32, 75.8f), (34, 75.1f), (36, 75.8f), (38, 75f) })
        {
            Read(store, minute, ("antigravity", left, Reset));
        }

        Assert.Equal(25, Assert.Single(Assert.Single(Of(store, 40)).Periods).Used, 0.01);
    }

    [Fact]
    public void A_glimpse_of_another_cycle_that_comes_straight_back_is_no_refill()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("antigravity", 100f, Reset));
        Read(store, 30, ("antigravity", 60f, Reset));
        Read(store, 32, ("antigravity", 100f, Reset.AddDays(3)));
        Read(store, 34, ("antigravity", 60f, Reset));
        Read(store, 60, ("antigravity", 50f, Reset));

        var period = Assert.Single(Assert.Single(Of(store, 61)).Periods);
        Assert.Equal((50, 100), (period.Used, period.Room));
    }

    [Fact]
    public void A_refill_before_the_reset_is_more_room_in_the_same_cycle()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("claude", 100f, Reset));
        Read(store, 60, ("claude", 40f, Reset));
        Read(store, 600, ("claude", 100f, Reset));
        Read(store, 660, ("claude", 70f, Reset));

        var period = Assert.Single(Assert.Single(Of(store, 661)).Periods);
        Assert.Equal((90, 160, 160), (period.Used, period.Room, period.Given));
    }

    [Fact]
    public void A_plan_has_one_full_limit_however_its_cycles_came_out()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double week = 7 * 24 * 60;
        Read(store, 0, ("claude", 100f, Reset));
        Read(store, 60, ("claude", 80f, Reset));
        Read(store, week, ("claude", 100f, Reset.AddDays(7)));
        Read(store, week + 60, ("claude", 80f, Reset.AddDays(7)));
        store.RecordWork("Mac", [Work(60, 2_000_000, 20), Work(week + 60, 4_000_000, 60)], Clock.T0);

        var account = Assert.Single(Of(store, week + 61));
        Assert.Equal([100, 100], account.Periods.Select(period => period.Given));
        Assert.Equal(200, account.Full!.Money, 0.01);
        Assert.Equal(15_000_000, account.Full.Tokens!.Value, 1);
        Assert.False(account.Full.Month);
        Assert.Equal(["model"], account.Full.Models);
    }

    [Fact]
    public void A_full_limit_is_that_of_the_model_most_used_lately()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        WorkRow By(string model, double at, long tokens, double usd) => new(Day(at), "claude", model, tokens, 0, 0, 0, 0, usd);
        var rows = new List<WorkRow>();
        Read(store, 0, ("claude", 100f, Reset));
        for (var i = 0; i < 6; i++)
        {
            Read(store, i * day + 60, ("claude", 90f - 10 * i, Reset));
            rows.Add(i < 3 ? By("old", i * day + 60, 1_000_000, 5) : By(i == 4 ? "new[.other]" : "new", i * day + 60, 2_000_000, 20));
        }
        store.RecordWork("Mac", rows, Clock.T0);

        var full = Assert.Single(Of(store, 5 * day + 61)).Full!;
        Assert.Equal(["new"], full.Models);
        Assert.Equal(200, full.Money, 0.01);
        Assert.Equal(20_000_000, full.Tokens!.Value, 1);
    }

    [Fact]
    public void Two_accounts_of_a_provider_share_a_days_work_by_what_each_ones_limit_lost()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("claude", 100f, Reset), ("claude-2", 100f, Reset));
        Read(store, 60, ("claude", 90f, Reset), ("claude-2", 70f, Reset));
        store.RecordWork("Mac", [Work(60, 4_000_000, 40)], Clock.T0);

        var accounts = Of(store, 61);
        Assert.Equal(10, accounts.Single(a => a.Key == "claude").Periods[0].Money!.Value, 0.01);
        Assert.Equal(30, accounts.Single(a => a.Key == "claude-2").Periods[0].Money!.Value, 0.01);
    }

    [Fact]
    public void Work_no_machine_reported_is_guessed_from_the_limit_and_marked()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        Read(store, 0, ("claude", 100f, Reset));
        Read(store, 60, ("claude", 80f, Reset));
        Read(store, day + 60, ("claude", 60f, Reset));
        Read(store, 2 * day + 60, ("claude", 50f, Reset));
        // The third day's work ran somewhere that sends nothing.
        store.RecordWork("Mac", [Work(60, 2_000_000, 20), Work(day + 60, 2_000_000, 20)], Clock.T0);

        var account = Assert.Single(Of(store, 2 * day + 61));
        var period = Assert.Single(account.Periods);
        Assert.Equal(50, period.Money!.Value, 0.01);
        Assert.Equal(10, period.MoneyGuess, 0.01);
        Assert.Equal(new SpendDay(0, 0, 10, 1_000_000), account.Days[Day(2 * day + 60)]);
    }

    [Fact]
    public void Tokens_the_provider_counted_itself_are_all_there_are()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("chatgpt", 100f, Reset));
        Read(store, 60, ("chatgpt", 50f, Reset));
        store.RecordAccountTokens("chatgpt", new Dictionary<DateOnly, long> { [DateOnly.FromDateTime(Clock.T0.UtcDateTime)] = 100_000_000 });
        // This machine saw a part of them, which says what a token cost.
        store.RecordWork("Mac", [Work(60, 40_000_000, 20, "chatgpt")], Clock.T0);

        var period = Assert.Single(Assert.Single(Of(store, 3 * 24 * 60)).Periods);
        Assert.Equal(100_000_000, period.Tokens!.Value);
        Assert.Equal((50, 0), (period.Money!.Value, period.MoneyGuess));
    }

    [Fact]
    public void A_cycle_refilled_early_is_over()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("chatgpt", 100f, Reset));
        Read(store, 60, ("chatgpt", 60f, Reset));
        Read(store, 90, ("chatgpt", 100f, Reset.AddDays(1)));
        Read(store, 120, ("chatgpt", 90f, Reset.AddDays(1)));

        Assert.Equal([false, true], Assert.Single(Of(store, 121)).Periods.Select(period => period.Open));
    }

    [Fact]
    public void A_day_the_machines_saw_has_its_own_price()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        Read(store, 0, ("chatgpt", 100f, Reset));
        Read(store, 60, ("chatgpt", 80f, Reset));
        Read(store, day + 60, ("chatgpt", 60f, Reset));
        var first = DateOnly.FromDateTime(Clock.T0.UtcDateTime);
        store.RecordAccountTokens("chatgpt", new Dictionary<DateOnly, long> { [first] = 10_000_000, [first.AddDays(1)] = 40_000_000 });
        // A dear model on the first, a cheap one on the next.
        store.RecordWork("Mac", [Work(60, 10_000_000, 20, "chatgpt"), Work(day + 60, 40_000_000, 10, "chatgpt")], Clock.T0);

        var account = Assert.Single(Of(store, 3 * day));
        Assert.Equal((20, 10), (account.Days[Day(60)].Money, account.Days[Day(day + 60)].Money));
    }

    [Fact]
    public void The_providers_own_count_running_behind_today_is_filled_up()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        Read(store, 0, ("chatgpt", 100f, Reset));
        Read(store, 60, ("chatgpt", 80f, Reset));
        Read(store, day + 60, ("chatgpt", 60f, Reset));
        store.RecordAccountTokens("chatgpt", new Dictionary<DateOnly, long>
        {
            [DateOnly.FromDateTime(Clock.T0.UtcDateTime)] = 40_000_000,
            [DateOnly.FromDateTime(Clock.T0.UtcDateTime).AddDays(1)] = 20_000_000,
        });

        // Yesterday's rate is 2M a percent; today's 20M for 20% still lacks something.
        var today = Assert.Single(Of(store, day + 61)).Days[Day(day + 60)];
        Assert.Equal(20_000_000, today.Tokens);
        Assert.True(today.TokensGuess > 0);
        Assert.Equal(0, Assert.Single(Of(store, 3 * day)).Days[Day(day + 60)].TokensGuess);
    }

    [Fact]
    public void While_the_providers_count_lags_today_the_machines_logs_and_model_rate_apply()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        var due = Clock.Minutes(20 * day);
        var first = DateOnly.FromDateTime(Clock.T0.UtcDateTime);
        Read(store, 0, ("chatgpt", 100f, due));
        var counts = new Dictionary<DateOnly, long>();
        var rows = new List<WorkRow>();
        // Three older days on a high-token model (4M/%), then three days on a dearer model (1.5M/%).
        for (var i = 0; i < 6; i++)
        {
            Read(store, i * day + 60, ("chatgpt", 90f - 10 * i, due));
            var tokens = i < 3 ? 40_000_000L : 15_000_000L;
            counts[first.AddDays(i)] = tokens;
            rows.Add(new(Day(i * day + 60), "chatgpt", i < 3 ? "old-model" : "new-model", tokens, 0, 0, 0, 0, 10));
        }
        // Today: 20% used, provider's own count lags at 3M, but the machine logged 28M on new-model.
        Read(store, 6 * day + 60, ("chatgpt", 20f, due));
        counts[first.AddDays(6)] = 3_000_000L;
        rows.Add(new(Day(6 * day + 60), "chatgpt", "new-model", 28_000_000L, 0, 0, 0, 0, 19));
        store.RecordAccountTokens("chatgpt", counts);
        store.RecordWork("Mac", rows, Clock.T0);

        var today = Assert.Single(Of(store, 6 * day + 61)).Days[Day(6 * day + 60)];
        Assert.Equal((19, 28_000_000, 0), (today.Money, today.Tokens, today.TokensGuess));

        // Without machine logs on day 7, the guess uses new-model's 1.5M/% (30M), not the pooled 2.75M/% (55M).
        Read(store, 7 * day + 60, ("chatgpt", 0f, due));
        var unlogged = Assert.Single(Of(store, 7 * day + 61)).Days[Day(7 * day + 60)];
        Assert.Equal(30_000_000, unlogged.Tokens + unlogged.TokensGuess, 1);
    }

    [Fact]
    public void An_offer_that_begins_inside_a_cycle_only_counts_from_there()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        static double At(int day, int hour) => (new DateTimeOffset(2026, 12, day, hour, 0, 0, TimeSpan.Zero) - Clock.T0).TotalMinutes;
        var (first, second) = (Clock.Minutes(At(23, 20)), Clock.Minutes(At(30, 20)));
        Read(store, At(16, 20), ("claude", 90f, first)); // the history begins with 10 gone
        Read(store, At(18, 12), ("claude", 70f, first));
        Read(store, At(22, 12), ("claude", 50f, first));
        Read(store, At(23, 20), ("claude", 100f, second));
        Read(store, At(24, 12), ("claude", 60f, second));

        // 30 at the usual size, then 70 at twice that; and a whole cycle at twice.
        Assert.Equal([170, 200], Assert.Single(Of(store, At(24, 13))).Periods.Select(period => period.Given));
    }

    private static void ReadOn(Store store, double minute, string plan, float left, DateTimeOffset reset) =>
        store.Record(Make.Snapshot(Clock.Minutes(minute), Make.Ok(ProviderId.Claude, new UsageWindow("7d", left, reset)) with { Plan = plan }), ["claude"]);

    [Fact]
    public void A_plan_counts_from_the_day_it_began_and_has_a_percent_of_its_own()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60, week = 7 * day;
        var second = Reset.AddDays(7);
        ReadOn(store, 0, "Pro", 100f, Reset);
        ReadOn(store, 60, "Pro", 50f, Reset);
        ReadOn(store, week, "Max", 100f, second);
        ReadOn(store, week + 60, "Max", 80f, second);
        ReadOn(store, week + 2 * day, "Max", 60f, second); // no machine told this one
        store.RecordWork("Mac", [Work(60, 5_000_000, 50), Work(week + 60, 10_000_000, 100)], Clock.T0);

        Assert.Equal([(DateTimeOffset.UnixEpoch, "Pro"), (Clock.Minutes(week), "Max")], store.Plans("claude"));
        var account = Assert.Single(Of(store, week + 2 * day + 1));
        Assert.Equal([("Pro", 21.42, true), ("Max", 107.10, true)], account.Plans.Select(plan => (plan.Name, plan.Monthly!.Value, plan.Listed)));
        Assert.Equal(100, account.Days[Day(week + 2 * day)].MoneyGuess, 0.01); // 20% at the 5 a percent of a Max, not a Pro's 1
        Assert.Equal(["Pro", "Max"], account.Periods.Select(period => period.Plan));
        Assert.Equal([100, 500], account.Periods.Select(period => Math.Round(period.MoneyMax!.Value)));
        Assert.Equal([20, 100], account.Periods.Select(period => Math.Round(period.Size)));
    }

    [Fact]
    public void A_price_told_by_the_account_wins_while_it_is_on_that_plan()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        ReadOn(store, 0, "Pro", 100f, Reset);
        ReadOn(store, 60, "Pro", 50f, Reset);
        store.SetPaid("claude", "Pro", 5.7);
        Assert.Equal((5.7, false), (Assert.Single(Of(store, 61)).Plans[0].Monthly, Assert.Single(Of(store, 61)).Plans[0].Listed));
        ReadOn(store, 70, "Max", 50f, Reset);
        Assert.Equal([5.7, 107.10], Assert.Single(Of(store, 71)).Plans.Select(plan => plan.Monthly!.Value));
        Assert.Null(store.Paid("claude", "Max"));
    }

    [Fact]
    public void What_a_cycle_could_have_come_to_is_the_same_for_every_one()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("claude", 60f, Reset)); // the history begins in the middle
        Read(store, 60, ("claude", 40f, Reset));
        Read(store, 7 * 24 * 60, ("claude", 100f, Reset.AddDays(7)));
        Read(store, 7 * 24 * 60 + 60, ("claude", 60f, Reset.AddDays(7)));
        Read(store, 14 * 24 * 60, ("claude", 100f, Reset.AddDays(14)));
        Read(store, 14 * 24 * 60 + 60, ("claude", 80f, Reset.AddDays(14)));
        Read(store, 21 * 24 * 60, ("claude", 100f, Reset.AddDays(21)));
        Read(store, 21 * 24 * 60 + 60, ("claude", 0f, Reset.AddDays(21)));
        store.RecordWork("Mac", [Work(60, 1_000_000, 20), Work(7 * 24 * 60 + 60, 4_000_000, 80),
            Work(14 * 24 * 60 + 60, 1_500_000, 30), Work(21 * 24 * 60 + 60, 11_000_000, 230)], Clock.T0);

        var periods = Assert.Single(Of(store, 21 * 24 * 60 + 61)).Periods;
        Assert.Equal((60, null), (periods[0].Share, periods[0].MoneyMax));
        // 360 for 180% in all, though the second and the third went at 2 and 1.5 a percent.
        Assert.Equal((40, 200), (periods[1].Share, periods[1].MoneyMax!.Value));
        Assert.Equal((20, 200), (periods[2].Share, periods[2].MoneyMax!.Value));
        // One that went entirely came to what it came to.
        Assert.Equal((100, 230, 11_000_000), (periods[3].Share, Math.Round(periods[3].MoneyMax!.Value, 6), Math.Round(periods[3].TokensMax!.Value)));
    }

    [Fact]
    public void A_budget_in_money_is_the_limit()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        void At(double minute, float left) => store.Record(
            Make.Snapshot(Clock.Minutes(minute), Make.Ok(ProviderId.Mistral, new UsageWindow("Vibe", left, Reset, Budget: 30, Currency: "EUR"))), ["mistral"]);
        At(0, 100f);
        At(60, 60f);

        // Not a euro passed off as a dollar: without a rate there is only the percentage.
        Assert.Null(Assert.Single(Assert.Single(Of(store, 61)).Periods).Money);

        Assert.Equal(["EUR"], store.Currencies());
        store.SetRate("EUR", 1.5);
        var account = Assert.Single(Of(store, 61));
        var period = Assert.Single(account.Periods);
        Assert.Equal((18, 45), (period.Money!.Value, account.Full!.Money));
        Assert.Equal(18, account.Days[Day(60)].Money, 0.01);
        Assert.Null(period.Tokens);
    }

    [Fact]
    public void Tokens_beside_a_budget_do_not_add_money()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        void At(double minute, float left) => store.Record(
            Make.Snapshot(Clock.Minutes(minute), Make.Ok(ProviderId.Mistral, new UsageWindow("Vibe", left, Reset, Budget: 30, Currency: "USD"))), ["mistral"]);
        At(0, 100f);
        At(60, 60f);
        store.RecordWork("account:mistral", [Work(60, 8_000_000, 11, "mistral")], Clock.T0);

        var account = Assert.Single(Of(store, 61));
        Assert.Equal((12, 8_000_000), (account.Days[Day(60)].Money, account.Days[Day(60)].Tokens));
        Assert.Equal((12, 8_000_000), (account.Periods[0].Money!.Value, account.Periods[0].Tokens!.Value));
        Assert.Equal((30, 20_000_000), (account.Full!.Money, account.Full.Tokens!.Value));
    }

    [Fact]
    public void Where_the_provider_told_a_day_by_model_nothing_is_added_to_it()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        void At(double minute, float left) => store.Record(
            Make.Snapshot(Clock.Minutes(minute), Make.Ok(ProviderId.Mistral, new UsageWindow("Vibe", left, Reset, Budget: 30, Currency: "USD"))), ["mistral"]);
        At(0, 100f);
        At(60, 60f);
        At(day + 60, 40f); // a dear model: many percent, few tokens
        At(2 * day + 60, 30f); // and a day the website was not asked for
        store.RecordWork("account:mistral", [Work(60, 80_000_000, 11, "mistral"), Work(day + 60, 100_000, 6, "mistral")], Clock.T0);

        var days = Assert.Single(Of(store, 2 * day + 61)).Days;
        Assert.Equal(0, days[Day(day + 60)].TokensGuess);
        Assert.True(days[Day(2 * day + 60)].TokensGuess > 0);
    }

    [Fact]
    public void Tokens_from_before_the_logs_are_not_priced_like_the_newest_model()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        Read(store, 0, ("chatgpt", 100f, Reset));
        var date = DateOnly.FromDateTime(Clock.T0.UtcDateTime);
        store.RecordAccountTokens("chatgpt", new[] { -60, 0, 40, 60 }.ToDictionary(offset => date.AddDays(offset), _ => 100_000_000L));
        store.RecordWork("Mac", [Work(0, 300_000_000, 30, "chatgpt"), Work(40 * day, 100_000_000, 50, "chatgpt")], Clock.T0);

        var days = Assert.Single(Of(store, 61 * day)).Days;
        Assert.Equal(20, days[Day(-60 * day)].Money, 0.01); // 80 for 400M, all of them
        Assert.Equal(50, days[Day(60 * day)].Money, 0.01); // the last weeks' 50 for 100M
    }

    [Fact]
    public void Without_any_logs_left_the_last_weeks_of_them_say_what_a_percent_is_worth()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        const double day = 24 * 60;
        var due = Clock.Minutes(60 * day);
        Read(store, 0, ("claude", 100f, due));
        var rows = new List<WorkRow>();
        for (var i = 0; i < 4; i++) { Read(store, i * day + 60, ("claude", 95f - 5 * i, due)); rows.Add(Work(i * day + 60, 1_000_000, 5)); }
        for (var i = 0; i < 4; i++) { Read(store, (30 + i) * day + 60, ("claude", 75f - 5 * i, due)); rows.Add(Work((30 + i) * day + 60, 1_000_000, 10) with { Model = "new" }); }
        store.RecordWork("Mac", rows, Clock.T0);
        Read(store, 40 * day, ("claude", 50f, due));

        var account = Assert.Single(Of(store, 40 * day + 1));
        Assert.Equal(20, account.Days[Day(40 * day)].MoneyGuess, 0.01); // 10% at 2 a percent, the newer model's
        Assert.Equal(200, account.Full!.Money, 0.01);
    }

    [Fact]
    public void Rates_are_turned_from_the_euro_to_the_dollar()
    {
        var rates = Prices.ParseRates("<E xmlns='x'><Cube><Cube time='2026-12-24'><Cube currency='USD' rate='1.2'/><Cube currency='GBP' rate='0.8'/></Cube></Cube></E>");
        Assert.Equal(1.2, rates["EUR"], 0.0001);
        Assert.Equal(1.5, rates["GBP"], 0.0001);
    }

    [Fact]
    public void Plan_prices_carry_their_currency_and_convert_to_dollars()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        ReadOn(store, 0, "Max", 100f, Reset);
        ReadOn(store, 60, "Max", 80f, Reset);
        store.Record(Make.Snapshot(Clock.Minutes(0), Make.Ok(ProviderId.Kimi, new UsageWindow("Monthly", 100f, Reset)) with { Plan = "Pro" }), ["kimi"]);
        store.Record(Make.Snapshot(Clock.Minutes(60), Make.Ok(ProviderId.Kimi, new UsageWindow("Monthly", 80f, Reset)) with { Plan = "Pro" }), ["kimi"]);

        // Without an EUR rate, euro plans leave MonthlyUsd null while dollar plans already know it.
        var withoutRate = Of(store, 61);
        var claudePlan = Assert.Single(withoutRate.Single(a => a.Key == "claude").Plans);
        Assert.Equal(("EUR", 107.10, (double?)null), (claudePlan.Currency, claudePlan.Monthly!.Value, claudePlan.MonthlyUsd));
        var kimiPlan = Assert.Single(withoutRate.Single(a => a.Key == "kimi").Plans);
        Assert.Equal(("USD", 39.0, 39.0), (kimiPlan.Currency, kimiPlan.Monthly!.Value, kimiPlan.MonthlyUsd!.Value));

        // With an EUR rate, euro plans convert and Wire.Spend carries both fields.
        store.SetRate("EUR", 1.2);
        var withRate = Of(store, 61);
        claudePlan = Assert.Single(withRate.Single(a => a.Key == "claude").Plans);
        Assert.Equal(128.52, claudePlan.MonthlyUsd!.Value, 0.01);

        var wire = Wire.Spend(withRate, Clock.Minutes(61));
        var claudeJson = wire["accounts"]!.AsArray().Single(node => (string?)node!["key"] == "claude")!["plans"]![0]!;
        Assert.Equal("EUR", (string?)claudeJson["currency"]);
        Assert.Equal(128.52, (double)claudeJson["monthlyUsd"]!, 0.01);
    }

    [Fact]
    public async Task Euro_rate_is_fetched_even_without_a_foreign_budget()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        using var http = new HttpClient(new StubHandler("<E xmlns='x'><Cube><Cube time='2026-12-24'><Cube currency='USD' rate='1.18'/></Cube></Cube></E>"));
        var prices = new Prices(store, http, Microsoft.Extensions.Logging.Abstractions.NullLogger<Prices>.Instance);

        await prices.RatesAsync(CancellationToken.None);

        Assert.Equal(1.18, store.Rate("EUR")!.Value, 0.0001);
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [Fact]
    public void With_percentages_alone_nothing_is_made_up()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("muse", 100f, Reset));
        Read(store, 60, ("muse", 60f, Reset));

        var account = Assert.Single(Of(store, 61));
        Assert.Null(Assert.Single(account.Periods).Money);
        Assert.Empty(account.Days);
    }

    [Fact]
    public void A_day_sent_again_never_shrinks()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        store.RecordWork("Mac", [Work(0, 500, 5)], Clock.T0);
        store.RecordWork("Mac", [Work(0, 300, 3)], Clock.T0);
        Assert.Equal(500, Assert.Single(store.Work()).Row.Tokens);

        store.RecordWork("Mac", [Work(0, 900, 9)], Clock.T0);
        store.RecordWork("mac", [Work(0, 800, 8)], Clock.T0); // same machine in another letter case does not double-count
        store.RecordWork("PC", [Work(0, 100, 1)], Clock.Minutes(5));
        Assert.Equal([900L, 100L], store.Work().Select(pair => pair.Row.Tokens).ToArray());
    }

    [Fact]
    public void An_account_says_which_models_it_was()
    {
        using var temp = new TempStore();
        using var store = temp.Open();
        Read(store, 0, ("claude", 100f, Reset), ("claude-2", 100f, Reset));
        Read(store, 60, ("claude", 90f, Reset), ("claude-2", 70f, Reset));
        store.RecordWork("Mac", [Work(60, 4_000_000, 40), Work(60, 400, 4) with { Model = "small" }, Work(60, 40, 4) with { Model = "small[2]" }], Clock.T0);

        var models = Of(store, 61).Single(account => account.Key == "claude").Models;
        Assert.Equal(["model", "small"], models.Keys.Order());
        Assert.Equal((10, 1_000_000), models["model"][Day(60)]);
        Assert.Equal((2, 110), models["small"][Day(60)]);
    }

    [Fact]
    public void A_report_with_anything_odd_in_it_is_refused_whole()
    {
        Api.WorkDay Good() => new("2026-12-26", "claude", "claude-opus-5-6", 1, 2, 3, 0, 4, null);
        Assert.Equal(10, Assert.Single(Api.WorkRows(new("Mac", [Good()])).Rows!).Tokens);

        Assert.Null(Api.WorkRows(new(" ", [Good()])).Rows);
        Assert.Null(Api.WorkRows(new("Mac", null)).Rows);
        foreach (var bad in new[]
        {
            Good() with { Day = "26.12.2026" }, Good() with { Provider = "nobody" }, Good() with { Model = "" },
            Good() with { Input = -1 }, Good() with { WrittenLong = 9 }, Good() with { Usd = -1 },
        })
        {
            Assert.Equal("Not a day's total: number 2", Api.WorkRows(new("Mac", [Good(), bad])).Wrong);
        }
    }

    [Fact]
    public void A_price_is_found_through_another_name_and_without_the_effort()
    {
        using var document = JsonDocument.Parse(
            """{ "gemini/gemini-4-helium": { "alias_of": "gemini/gemini-helium" }, "gemini/gemini-helium": { "input_cost_per_token": 1.5e-6, "output_cost_per_token": 7.5e-6 } }""");
        var table = Prices.Parse(document.RootElement);
        Assert.Equal(1.5, Prices.Find(table, "gemini-4-helium")!.Input, 0.0001);
        Assert.NotNull(Prices.Find(table, "gemini-4-helium-tiered-high"));
        Assert.Null(Prices.Find(table, "gemini-4-high-helium"));
        Assert.Null(Prices.Find(table, "high"));
    }

    [Fact]
    public void A_price_is_found_under_the_vendors_own_name_first()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "azure/claude-opus-5-6": { "input_cost_per_token": 9e-6, "output_cost_per_token": 9e-6 },
              "claude-opus-5-6": { "input_cost_per_token": 4e-6, "output_cost_per_token": 2e-5, "cache_read_input_token_cost": 2e-7,
                "cache_creation_input_token_cost": 5e-6, "cache_creation_input_token_cost_above_1hr": 8e-6 },
              "meta/muse-wonder-1.0": { "input_cost_per_token": 4e-6, "output_cost_per_token": 2e-5 },
              "free": { "input_cost_per_token": 0, "output_cost_per_token": 0 }
            }
            """);
        var table = Prices.Parse(document.RootElement);

        var row = new WorkRow("2026-12-26", "claude", "claude-opus-5-6", 1_000_000, 1_000_000, 2_000_000, 1_000_000, 1_000_000);
        Assert.Equal(4 + 0.2 + 5 + 8 + 20, Prices.Find(table, "claude-opus-5-6")!.Of(row), 1e-6);
        Assert.NotNull(Prices.Find(table, "claude-opus-5-6-20261201"));
        Assert.NotNull(Prices.Find(table, "claude-opus-5-6[1a2b]"));
        Assert.NotNull(Prices.Find(table, "muse-wonder-1.0"));
        Assert.Null(Prices.Find(table, "free"));
    }
}
