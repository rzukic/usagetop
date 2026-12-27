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
        store.RecordWork("PC", [Work(0, 100, 1)], Clock.Minutes(5));
        Assert.Equal([900L, 100L], store.Work().Select(pair => pair.Row.Tokens).ToArray());
    }

    private const string Answer = """
        [{"_tag":"Exit","requestId":"1","exit":{"_tag":"Success","value":{"buckets":[
          {"day":"2026-12-26","provider":"claude","model":"claude-opus-5-6","sourcePath":"/a","totals":{"uncachedInputTokens":1,"cachedInputTokens":20,"cacheCreationTokens":3,"outputTokens":4,"reasoningTokens":2},"costUsd":1.5,"costSource":"modelPriced"},
          {"day":"2026-12-26","provider":"claude","model":"claude-opus-5-6","sourcePath":"/b","totals":{"uncachedInputTokens":10,"cachedInputTokens":0,"cacheCreationTokens":0,"outputTokens":0},"costUsd":0.5,"costSource":"modelPriced"},
          {"day":"2026-12-26","provider":"codex","model":"new","totals":{"uncachedInputTokens":7},"costUsd":0,"costSource":"unpriced"},
          {"day":"2026-12-26","provider":"grok","model":"x","totals":{"uncachedInputTokens":7},"costUsd":0,"costSource":"unpriced"}]}}}]
        """;

    [Fact]
    public void T3s_answer_is_a_row_for_each_day_provider_and_model()
    {
        var rows = T3.Parse(Answer)!;
        Assert.Equal(2, rows.Count);
        Assert.Equal(new WorkRow("2026-12-26", "claude", "claude-opus-5-6", 11, 20, 3, 0, 4, 2), rows[0]);
        Assert.Equal(("chatgpt", 7L, null), (rows[1].Provider, rows[1].Tokens, rows[1].Usd));
    }

    [Theory]
    [InlineData("{\"_tag\":\"Exit\",\"requestId\":\"1\",\"exit\":{\"_tag\":\"Failure\",\"cause\":[]}}")]
    [InlineData("{\"_tag\":\"Exit\"}")]
    [InlineData("nonsense")]
    public void A_failure_of_T3s_is_no_answer(string answer) => Assert.Null(T3.Parse(answer));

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
    public void Machines_are_kept_by_name_and_sealed()
    {
        var credentials = Credentials.InMemory(new Plain());
        credentials.SetT3Machine(new("Mac", "https://a", "k1", "UTC"));
        credentials.SetT3Machine(new("PC", "https://b", "k2", "UTC"));
        credentials.SetT3Machine(new("Mac", "https://a", "k3", "UTC"));
        Assert.Equal(["k2", "k3"], credentials.T3Machines().Select(machine => machine.Key));
        Assert.True(credentials.RemoveT3Machine("PC"));
        Assert.False(credentials.RemoveT3Machine("PC"));
        Assert.Single(credentials.T3Machines());
    }

    private sealed class Plain : ISecretSealer
    {
        public string Seal(string value) => value;
        public string? Unseal(string value) => value;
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
