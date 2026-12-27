using System.Text.Json;

namespace AiUsage.Data;

/// <summary>A machine whose T3 Code is asked what its coding agents went through. The zone is the one its days are cut in.</summary>
public sealed record T3Machine(string Name, string Url, string Key, string Zone);

/// <summary>
/// Token storage. Every value is sealed before it reaches the disk, by whatever
/// <see cref="ISecretSealer"/> suits the machine: DPAPI in the Windows app, AES
/// under a supplied key on the server.
///
/// An instance speaks for one account of each provider. The one built from a path
/// is the first account; <see cref="For"/> gives another account a view of the
/// same file whose provider settings are kept under that account's own names.
/// Providers, sign-in and renewal take whichever view they are handed and never
/// need to know there are others.
/// </summary>
public sealed class Credentials
{
    private const string KeyKimiChina = "kimi_china";
    private const string KeyMistralBudget = "mistral_budget";
    private const string KeyMistralSpent = "mistral_spent";
    private const string KeyMistralWeb = "mistral_web";
    private const string KeyServerUrl = "server_url";
    private const string KeyServerToken = "server_token";
    private const string KeyAccounts = "accounts";
    private const string KeyT3Machines = "t3_machines";

    /// <summary>The file and what is in it, shared by every account's view.</summary>
    private sealed class Vault(string? path, ISecretSealer sealer)
    {
        public readonly object Gate = new();
        public readonly string? Path = path;
        public readonly ISecretSealer Sealer = sealer;
        public Dictionary<string, string> Values = [];
    }

    private readonly Vault _vault;

    public Credentials(string path, ISecretSealer sealer)
    {
        _vault = new Vault(path, sealer);
        _vault.Values = Load();
        Slot = "";
    }

    /// <summary>
    /// Credentials kept in memory only: none are read, and none are written. For
    /// drawing sample data with no account of the user's anywhere near it.
    /// </summary>
    public static Credentials InMemory(ISecretSealer sealer) => new(new Vault(null, sealer), "");

    private Credentials(Vault vault, string slot)
    {
        _vault = vault;
        Slot = slot;
    }

    /// <summary>Which account this view speaks for; empty for the first.</summary>
    public string Slot { get; }

    /// <summary>The view of another account of the same providers. The empty slot is the first account.</summary>
    public Credentials For(string slot) =>
        slot == Slot ? this : new Credentials(_vault, slot);

    // ---- Per-provider values, in this view's account ------------------------

    public string? Token(ProviderId id) => Get(KeyToken(id))?.Trim() is { Length: > 0 } value
        ? value
        : null;

    public void SetToken(ProviderId id, string? value)
    {
        Set(KeyToken(id), value?.Trim());
        if (!string.IsNullOrWhiteSpace(value)) Enlist(id);
    }

    public string? RefreshToken(ProviderId id) => Get(KeyRefresh(id)) is { Length: > 0 } value
        ? value
        : null;

    public void SetRefreshToken(ProviderId id, string? value) => Set(KeyRefresh(id), value);

    /// <summary>Epoch millis at which the access token expires; 0 when unknown.</summary>
    public long ExpiresAt(ProviderId id) =>
        long.TryParse(Get(KeyExpires(id)), out var value) ? value : 0L;

    public void SetExpiresAt(ProviderId id, long value) =>
        Set(KeyExpires(id), value > 0L ? value.ToString() : null);

    /// <summary>ChatGPT account id, needed as a header on the usage endpoint.</summary>
    public string? AccountId(ProviderId id) => Get(KeyAccount(id)) is { Length: > 0 } value
        ? value
        : null;

    public void SetAccountId(ProviderId id, string? value) => Set(KeyAccount(id), value);

    /// <summary>True when the provider was set up through the browser flow.</summary>
    public bool IsSignedIn(ProviderId id) => RefreshToken(id) != null;

    /// <summary>
    /// True when the access token belongs to a CLI on this machine rather than to
    /// a sign-in of our own. A borrowed token is read from the CLI's file again on
    /// every refresh and never renewed here: the refresh token behind it is
    /// single-use, so renewing it would sign the CLI out.
    /// </summary>
    public bool Borrowed(ProviderId id) => Get(KeyBorrowed(id)) == "true";

    public void SetBorrowed(ProviderId id, bool value) => Set(KeyBorrowed(id), value ? "true" : null);

    public void SignOut(ProviderId id)
    {
        Update(values =>
        {
            values.Remove(KeyToken(id));
            values.Remove(KeyRefresh(id));
            values.Remove(KeyExpires(id));
            values.Remove(KeyAccount(id));
            values.Remove(KeyBorrowed(id));
            if (id == ProviderId.Mistral) values.Remove(Scoped(KeyMistralWeb));
        });
    }

    /// <summary>
    /// Stores a whole session in one write. Setting the fields one at a time would
    /// leave a window where the new access token sits beside the old refresh token,
    /// and a crash inside it loses a refresh token that can never be asked for
    /// again.
    /// </summary>
    public void SetSession(
        ProviderId id,
        string access,
        string? refresh,
        long expiresAt,
        string? accountId,
        bool borrowed)
    {
        Update(values =>
        {
            values[KeyToken(id)] = access.Trim();
            Put(values, KeyRefresh(id), refresh);
            Put(values, KeyExpires(id), expiresAt > 0L ? expiresAt.ToString() : null);
            if (accountId != null) values[KeyAccount(id)] = accountId;
            Put(values, KeyBorrowed(id), borrowed ? "true" : null);
        });
        Enlist(id);
    }

    /// <summary>
    /// Stores a token typed or pasted in by hand. Whatever session was there
    /// before is over: leaving its refresh token behind would have the next
    /// renewal quietly write the old account's token back over the new one. An
    /// empty value clears the provider, which is how the field signs you out.
    /// </summary>
    public void SetManualToken(ProviderId id, string? value)
    {
        var trimmed = value?.Trim();
        Update(values =>
        {
            Put(values, KeyToken(id), trimmed);
            values.Remove(KeyRefresh(id));
            values.Remove(KeyExpires(id));
            values.Remove(KeyBorrowed(id));
            if (string.IsNullOrEmpty(trimmed)) values.Remove(KeyAccount(id));
        });
        if (!string.IsNullOrEmpty(trimmed)) Enlist(id);
    }

    public bool KimiChina() => Get(Scoped(KeyKimiChina)) == "true";

    public void SetKimiChina(bool value) => Set(Scoped(KeyKimiChina), value ? "true" : "false");

    public double? MistralBudget() =>
        double.TryParse(Get(Scoped(KeyMistralBudget)), out var value) ? value : null;

    public void SetMistralBudget(double? value) =>
        Set(Scoped(KeyMistralBudget), value is > 0.0 ? value.Value.ToString("R") : null);

    public double? MistralSpent() =>
        double.TryParse(Get(Scoped(KeyMistralSpent)), out var value) ? value : null;

    public void SetMistralSpent(double? value) =>
        Set(Scoped(KeyMistralSpent), value is >= 0.0 ? value.Value.ToString("R") : null);

    /// <summary>The session of Mistral's website: only that is told the tokens, a key is not.</summary>
    public string? MistralWeb() => Get(Scoped(KeyMistralWeb)) is { Length: > 0 } value ? value : null;

    public void SetMistralWeb(string? value) => Set(Scoped(KeyMistralWeb), value?.Trim());

    // ---- The server the app reads from (one per file) ------------------------

    /// <summary>
    /// The address of a usagetop server. While one is set the app reads from it
    /// and asks no provider anything itself.
    /// </summary>
    public string? ServerUrl() => Get(KeyServerUrl) is { Length: > 0 } value ? value : null;

    public string? ServerToken() => Get(KeyServerToken) is { Length: > 0 } value ? value : null;

    /// <summary>Both together, so a half-written pair is never used. A null address turns the server off.</summary>
    public void SetServer(string? url, string? token)
    {
        Update(values =>
        {
            Put(values, KeyServerUrl, url?.Trim());
            Put(values, KeyServerToken, string.IsNullOrWhiteSpace(url) ? null : token?.Trim());
        });
    }

    // ---- Machines (one list per file) ----------------------------------------

    public IReadOnlyList<T3Machine> T3Machines()
    {
        try { return Get(KeyT3Machines) is { } json ? JsonSerializer.Deserialize<List<T3Machine>>(json) ?? [] : []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Adds a machine, or replaces the one of that name.</summary>
    public void SetT3Machine(T3Machine machine)
    {
        lock (_vault.Gate)
        {
            Set(KeyT3Machines, JsonSerializer.Serialize(T3Machines().Where(other => other.Name != machine.Name).Append(machine)));
        }
    }

    public bool RemoveT3Machine(string name)
    {
        lock (_vault.Gate)
        {
            var left = T3Machines().Where(machine => machine.Name != name).ToList();
            if (left.Count == T3Machines().Count) return false;
            Set(KeyT3Machines, left.Count > 0 ? JsonSerializer.Serialize(left) : null);
            return true;
        }
    }

    // ---- Accounts (one list per file) ----------------------------------------

    private sealed class AccountBook
    {
        public int Next { get; set; } = 2;

        /// <summary>
        /// The providers whose first account is in the list, by key. Null in a
        /// book written before accounts could be removed: it is filled on first
        /// read with the first accounts that hold something.
        /// </summary>
        public List<string>? Firsts { get; set; }

        /// <summary>Extra accounts as "provider-slot" keys, in the order they were added.</summary>
        public List<string> Extra { get; set; } = [];

        /// <summary>Names by account key; the first accounts can carry one too.</summary>
        public Dictionary<string, string> Names { get; set; } = [];
    }

    /// <summary>
    /// Every account that has been added, grouped by provider in catalogue order:
    /// a provider's first account, if it is in the list, then any added since.
    /// The list starts empty; an account joins it when it is added, or when a
    /// sign-in or key is stored for it.
    /// </summary>
    public IReadOnlyList<Account> Accounts()
    {
        var book = Book();
        var accounts = new List<Account>();
        foreach (var info in ProviderCatalog.All)
        {
            if (book.Firsts!.Contains(info.Key))
            {
                accounts.Add(new Account(info.Id, "", book.Names.GetValueOrDefault(info.Key)));
            }
            foreach (var key in book.Extra)
            {
                if (Account.Parse(key) is not { } parsed || parsed.Provider != info.Id) continue;
                accounts.Add(new Account(info.Id, parsed.Slot, book.Names.GetValueOrDefault(key)));
            }
        }
        return accounts;
    }

    public Account? FindAccount(string key) =>
        Accounts().FirstOrDefault(account => account.Key == key);

    /// <summary>
    /// Adds an account of a provider and returns it. The first one a provider gets
    /// is its first account, the one with the plain key ("claude"); a removed
    /// first account's history comes back with it. Any after that get numbered
    /// slots, never reused, so a removed one's history is never read as a new
    /// one's.
    /// </summary>
    public Account AddAccount(ProviderId provider, string? name)
    {
        Account? added = null;
        UpdateBook(book =>
        {
            var key0 = ProviderCatalog.Of(provider).Key;
            if (!book.Firsts!.Contains(key0))
            {
                book.Firsts.Add(key0);
                if (Clean(name) is { } first) book.Names[key0] = first;
                else book.Names.Remove(key0);
                added = new Account(provider, "", Clean(name));
                return;
            }

            var slot = book.Next.ToString(System.Globalization.CultureInfo.InvariantCulture);
            book.Next++;
            var key = Account.KeyOf(provider, slot);
            book.Extra.Add(key);
            if (Clean(name) is { } named) book.Names[key] = named;
            added = new Account(provider, slot, Clean(name));
        });
        return added!;
    }

    public void RenameAccount(string key, string? name)
    {
        UpdateBook(book =>
        {
            if (Clean(name) is { } named) book.Names[key] = named;
            else book.Names.Remove(key);
        });
    }

    /// <summary>
    /// Takes an account out of the list and forgets everything stored for it:
    /// its sign-in or key and its settings. Its history is not touched.
    /// </summary>
    public bool RemoveAccount(string key)
    {
        if (Account.Parse(key) is not { } parsed) return false;

        var removed = false;
        lock (_vault.Gate)
        {
            var view = For(parsed.Slot);
            view.SignOut(parsed.Provider);
            Set(view.Scoped(KeyKimiChina), null);
            Set(view.Scoped(KeyMistralBudget), null);
            Set(view.Scoped(KeyMistralSpent), null);
            UpdateBook(book =>
            {
                removed = parsed.Slot.Length == 0
                    ? book.Firsts!.Remove(ProviderCatalog.Of(parsed.Provider).Key)
                    : book.Extra.Remove(key);
                book.Names.Remove(key);
            });
        }
        return removed;
    }

    private static string? Clean(string? name) =>
        name?.Trim() is { Length: > 0 } trimmed ? trimmed[..Math.Min(trimmed.Length, 40)] : null;

    private AccountBook ReadBook()
    {
        try
        {
            return Get(KeyAccounts) is { } json
                ? JsonSerializer.Deserialize<AccountBook>(json) ?? new AccountBook()
                : new AccountBook();
        }
        catch (JsonException)
        {
            return new AccountBook();
        }
    }

    private void UpdateBook(Action<AccountBook> change)
    {
        lock (_vault.Gate)
        {
            var book = Book();
            change(book);
            Set(KeyAccounts, JsonSerializer.Serialize(book));
        }
    }

    /// <summary>
    /// The book, with its first accounts settled. A book from before accounts
    /// could be removed keeps the first accounts that hold a sign-in or a key,
    /// and drops the empty ones every provider used to have whether wanted or not.
    /// </summary>
    private AccountBook Book()
    {
        lock (_vault.Gate)
        {
            var book = ReadBook();
            if (book.Firsts != null) return book;

            var first = For("");
            book.Firsts = ProviderCatalog.All
                .Where(info => first.Token(info.Id) != null || first.RefreshToken(info.Id) != null)
                .Select(info => info.Key)
                .ToList();
            Set(KeyAccounts, JsonSerializer.Serialize(book));
            return book;
        }
    }

    /// <summary>A sign-in or key stored for a first account puts it in the list.</summary>
    private void Enlist(ProviderId id)
    {
        if (Slot.Length != 0) return;
        var key = ProviderCatalog.Of(id).Key;
        lock (_vault.Gate)
        {
            if (Book().Firsts!.Contains(key)) return;
            UpdateBook(book => book.Firsts!.Add(key));
        }
    }

    // ---- Keys ----------------------------------------------------------------

    /// <summary>The first account's names are the ones used before accounts existed.</summary>
    private string Scoped(string key) => Slot.Length == 0 ? key : $"{key}-{Slot}";

    private string KeyToken(ProviderId id) => Scoped($"token_{ProviderCatalog.Of(id).Key}");

    private string KeyRefresh(ProviderId id) => Scoped($"refresh_{ProviderCatalog.Of(id).Key}");

    private string KeyExpires(ProviderId id) => Scoped($"expires_{ProviderCatalog.Of(id).Key}");

    private string KeyAccount(ProviderId id) => Scoped($"account_{ProviderCatalog.Of(id).Key}");

    private string KeyBorrowed(ProviderId id) => Scoped($"borrowed_{ProviderCatalog.Of(id).Key}");

    private string? Get(string key)
    {
        lock (_vault.Gate) return _vault.Values.TryGetValue(key, out var value) ? value : null;
    }

    private void Set(string key, string? value) => Update(values => Put(values, key, value));

    private static void Put(Dictionary<string, string> values, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) values.Remove(key);
        else values[key] = value;
    }

    private void Update(Action<Dictionary<string, string>> change)
    {
        lock (_vault.Gate)
        {
            change(_vault.Values);
            Save();
        }
    }

    // ---- Storage ----------------------------------------------------------

    private Dictionary<string, string> Load()
    {
        try
        {
            if (_vault.Path == null || !File.Exists(_vault.Path)) return new(StringComparer.Ordinal);
            var json = File.ReadAllText(_vault.Path);
            var sealedValues = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (sealedValues == null) return new(StringComparer.Ordinal);

            var plain = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, sealedValue) in sealedValues)
            {
                var value = _vault.Sealer.Unseal(sealedValue);
                if (value != null) plain[key] = value;
            }
            return plain;
        }
        catch
        {
            return new(StringComparer.Ordinal);
        }
    }

    private void Save()
    {
        if (_vault.Path == null) return;
        try
        {
            var sealedValues = _vault.Values.ToDictionary(pair => pair.Key, pair => _vault.Sealer.Seal(pair.Value));
            AtomicFile.WriteAllText(_vault.Path, JsonSerializer.Serialize(sealedValues));
        }
        catch
        {
            // Losing a write is better than crashing the settings screen.
        }
    }
}
