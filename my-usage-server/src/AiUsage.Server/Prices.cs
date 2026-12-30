using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace AiUsage.Server;

/// <summary>What a million tokens of a model cost, in dollars.</summary>
public sealed record ModelPrice(double Input, double Cached, double Written, double WrittenLong, double Output)
{
    public double Of(WorkRow row) =>
        (row.Input * Input + row.Cached * Cached + (row.Written - row.WrittenLong) * Written
            + row.WrittenLong * WrittenLong + row.Output * Output) / 1e6;
}

/// <summary>
/// API list prices, from LiteLLM's public table. It is asked for only when a
/// machine has sent work for a model without a price, and then at most once a day;
/// nothing about the user goes with the request. The same for the European Central
/// Bank's daily rates, so plan prices in euros and budgets in other currencies turn
/// into dollars.
/// </summary>
public sealed class Prices(Store store, HttpClient http, ILogger<Prices> logger) : BackgroundService
{
    private const string Source = "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";
    private const string RateSource = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml";
    private static readonly TimeSpan Again = TimeSpan.FromDays(1);
    private static readonly TimeSpan Look = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _wake = new(0, 1);
    private DateTimeOffset _asked = DateTimeOffset.MinValue, _askedRates = DateTimeOffset.MinValue;
    private IReadOnlyDictionary<string, ModelPrice> _table = new Dictionary<string, ModelPrice>();

    /// <summary>The rows with a price wherever one is known; what a machine worked out itself stands.</summary>
    public IReadOnlyList<WorkRow> Fill(IReadOnlyList<WorkRow> rows) =>
        rows.Select(row => row.Usd != null ? row : row with { Usd = Find(_table, row.Model)?.Of(row) }).ToList();

    /// <summary>New work is in: price what has no price yet.</summary>
    public void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { /* Already woken. */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await RatesAsync(stopping);
                await PriceAsync(stopping);
                await _wake.WaitAsync(Look, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogWarning("No prices this time: {Message}", exception.Message);
                await Task.Delay(TimeSpan.FromMinutes(5), stopping).ContinueWith(_ => { }, CancellationToken.None);
            }
        }
    }

    internal async Task RatesAsync(CancellationToken cancellation)
    {
        var currencies = store.Currencies().Append("EUR").Distinct(StringComparer.Ordinal).ToList();
        if (DateTimeOffset.UtcNow - _askedRates < Again) return;
        var rates = ParseRates(await http.GetStringAsync(RateSource, cancellation));
        _askedRates = DateTimeOffset.UtcNow;
        foreach (var currency in currencies)
        {
            if (rates.TryGetValue(currency, out var rate)) store.SetRate(currency, rate);
        }
    }

    /// <summary>What one of each currency is in dollars, from a table of what a euro is in each.</summary>
    internal static IReadOnlyDictionary<string, double> ParseRates(string xml)
    {
        var table = XDocument.Parse(xml).Descendants()
            .Where(cube => cube.Attribute("currency") != null && cube.Attribute("rate") != null)
            .ToDictionary(cube => cube.Attribute("currency")!.Value, cube => double.Parse(cube.Attribute("rate")!.Value, CultureInfo.InvariantCulture));
        if (!table.TryGetValue("USD", out var dollars)) return new Dictionary<string, double>();
        table["EUR"] = 1;
        return table.Where(pair => pair.Value > 0).ToDictionary(pair => pair.Key, pair => dollars / pair.Value);
    }

    internal async Task PriceAsync(CancellationToken cancellation)
    {
        if (Apply() == 0 || DateTimeOffset.UtcNow - _asked < Again) return;
        _asked = DateTimeOffset.UtcNow;
        await using var body = await http.GetStreamAsync(Source, cancellation);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellation);
        _table = Parse(document.RootElement);
        Apply();
    }

    /// <summary>Prices every row it can and returns how many are left without one.</summary>
    private int Apply()
    {
        var left = 0;
        foreach (var (machine, row) in store.Work(unpriced: true))
        {
            if (Find(_table, row.Model) is { } price) store.PriceWork(machine, row, price.Of(row));
            else left++;
        }
        return left;
    }

    /// <summary>The model by its own name, else under any vendor's prefix; a date or "[1m]" at the end does not matter.</summary>
    internal static ModelPrice? Find(IReadOnlyDictionary<string, ModelPrice> table, string model)
    {
        var name = model.Split('[')[0].Trim().ToLowerInvariant();
        if (name.Length > 9 && name[^9] == '-' && name[^8..].All(char.IsAsciiDigit)) name = name[..^9];
        // Then without how hard it was told to think: "gemini-4-hydrogen-tiered-high".
        while (true)
        {
            if (table.TryGetValue(name, out var price)) return price;
            var cut = name.LastIndexOf('-');
            if (cut < 0 || name[(cut + 1)..] is not ("minimal" or "low" or "medium" or "high" or "xhigh" or "tiered" or "trial" or "n")) return null;
            name = name[..cut];
        }
    }

    internal static IReadOnlyDictionary<string, ModelPrice> Parse(JsonElement root)
    {
        var table = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
        static string Own(string name) => name[(name.LastIndexOf('/') + 1)..].ToLowerInvariant();
        // A name without a prefix is the vendor's own price and wins over a reseller's.
        foreach (var bare in new[] { true, false })
        {
            foreach (var entry in root.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object || entry.Name.Contains('/') == bare) continue;
                double Per(string field, double fallback) =>
                    entry.Value.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() * 1e6 : fallback;

                var input = Per("input_cost_per_token", 0);
                var output = Per("output_cost_per_token", 0);
                if (input <= 0 || output <= 0) continue;
                var written = Per("cache_creation_input_token_cost", input);
                table.TryAdd(Own(entry.Name), new ModelPrice(
                    input,
                    Per("cache_read_input_token_cost", input),
                    written,
                    Per("cache_creation_input_token_cost_above_1hr", written),
                    output));
            }
        }

        // Some are only another name for one with a price.
        foreach (var entry in root.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("alias_of", out var other)
                && other.ValueKind == JsonValueKind.String && table.TryGetValue(Own(other.GetString()!), out var price))
            {
                table.TryAdd(Own(entry.Name), price);
            }
        }
        return table;
    }
}
