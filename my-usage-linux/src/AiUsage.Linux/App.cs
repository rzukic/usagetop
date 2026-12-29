using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using AiUsage.Ui;
using AiUsage.Views;

namespace AiUsage;

/// <summary>How this copy was asked to start.</summary>
public sealed record StartOptions(bool Hidden = false, bool Sample = false, string? StateFile = null);

/// <summary>
/// The app is a tray icon and one panel. It stays running with the panel put
/// away, answers the `usagetop` command line over its socket, and is the only
/// copy in the session.
/// </summary>
public sealed class App : Application
{
    public static StartOptions Options { get; set; } = new();

    /// <summary>How often a new reading is fetched while nothing asks for one.</summary>
    private static readonly TimeSpan RefreshPeriod = TimeSpan.FromMinutes(5);

    /// <summary>A reading younger than this is what someone opening the panel came to see.</summary>
    private static readonly TimeSpan FreshEnough = TimeSpan.FromMinutes(1);

    private AppModel _model = null!;
    private PanelWindow? _panel;
    private TrayIcon? _tray;
    private NativeMenuItem? _trayUpdate;
    private string? _trayDrawn;
    private bool _railShowsUpdate;
    private IDisposable? _listener;
    private DispatcherTimer? _clock;
    private DateTimeOffset _barSeenAt = DateTimeOffset.MinValue;

    /// <summary>
    /// The tray icon stands aside while a desktop's bar shows the limits, which
    /// asks for them twice a minute; it comes back when that has stopped.
    /// </summary>
    private bool TrayWanted => DateTimeOffset.UtcNow - _barSeenAt > TimeSpan.FromSeconds(90);
    private DispatcherTimer? _refresher;

    public override void Initialize()
    {
        Name = "usagetop";
        Styles.Add(new FluentTheme());
        Styles.Add(ScrollBars.Style());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            if (!Ipc.TryListen(AnswerAsync, out _listener))
            {
                // Another copy got there first: it shows its panel, this one leaves.
                Ipc.Send("show");
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
                base.OnFrameworkInitializationCompleted();
                return;
            }
            desktop.Exit += (_, _) => _listener?.Dispose();

            // An update an earlier run downloaded goes in before anything is shown,
            // and the new version takes over once this process exits.
            if (!Options.Sample && Updater.Current.Start(Options.Hidden))
            {
                _listener?.Dispose();
                _listener = null;
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
                base.OnFrameworkInitializationCompleted();
                return;
            }
            Updater.Current.Changed += () => Dispatcher.UIThread.Post(OnUpdaterChanged);

            Look.Dark = ActualThemeVariant == ThemeVariant.Dark;
            ActualThemeVariantChanged += (_, _) =>
            {
                Look.Dark = ActualThemeVariant == ThemeVariant.Dark;
                // The window's shadow and backdrop are set once, so it is made again.
                var visible = _panel?.IsVisible ?? false;
                ReplacePanel();
                if (visible) Panel().Reveal();
                UpdateTray();
            };

            SecretKey.EnsureFolder();
            _model = Options.Sample ? AppModel.Sample(Options.StateFile) : AppModel.Load();
            _model.Changed += () => Dispatcher.UIThread.Post(OnChanged);
            UpdateTray();
            _ = _model.RefreshAsync();

            // Countdowns and "3m ago" move on without a new reading.
            _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _clock.Tick += (_, _) => OnChanged();
            _clock.Start();

            _refresher = new DispatcherTimer { Interval = RefreshPeriod };
            _refresher.Tick += (_, _) => _ = _model.RefreshAsync();
            _refresher.Start();

            if (!Options.Hidden) Panel().Reveal();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void OnChanged()
    {
        UpdateTray();
        // Settings is not redrawn under someone typing in it; it redraws itself when saved.
        if (_panel is { IsVisible: true } && !_panel.View.Editing) _panel.View.Rebuild();
    }

    private void OnUpdaterChanged()
    {
        UpdateTray();
        var waiting = Updater.Current.State == Updater.Phase.Ready;
        if (_railShowsUpdate != waiting)
        {
            _railShowsUpdate = waiting;
            if (_panel is { IsVisible: true } && !_panel.View.Editing) _panel.View.Rebuild();
        }
    }

    // ---- Panel ----

    private PanelWindow Panel()
    {
        if (_panel != null) return _panel;
        _panel = new PanelWindow(_model);
        _panel.QuitRequested += Quit;
        _panel.View.QuitRequested += Quit;
        _panel.View.SampleRequested += () => _model.ShowSample();
        _panel.View.DashboardOpened += () => _panel.Hide();
        // Someone opening the panel came for a current reading.
        _panel.Opened += (_, _) => RefreshIfStale();
        _panel.Activated += (_, _) => RefreshIfStale();
        return _panel;
    }

    private void RefreshIfStale()
    {
        if (_model.Repository is { } repository && !repository.IsFresh(FreshEnough)) _ = _model.RefreshAsync();
    }

    private void ReplacePanel()
    {
        _panel?.Close();
        _panel = null;
    }

    private void Quit()
    {
        Updater.Current.ApplyOnQuit();
        _tray?.Dispose();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    // ---- Tray ----

    private void UpdateTray()
    {
        if (_tray == null)
        {
            var open = new NativeMenuItem("Open usagetop");
            open.Click += (_, _) => Panel().Reveal();
            var refresh = new NativeMenuItem("Refresh now");
            refresh.Click += (_, _) => _ = _model.RefreshAsync(force: true);
            _trayUpdate = new NativeMenuItem("Restart to update") { IsVisible = false };
            _trayUpdate.Click += (_, _) =>
            {
                if (Updater.Current.RestartToUpdate(Options.Hidden)) Quit();
            };
            var quit = new NativeMenuItem("Quit");
            quit.Click += (_, _) => Quit();

            _tray = new TrayIcon
            {
                Menu = new NativeMenu { Items = { open, refresh, _trayUpdate, new NativeMenuItemSeparator(), quit } },
                // Set before it is attached: a tray with no tooltip at all cannot be.
                ToolTipText = "usagetop",
                Icon = TrayArt.Icon(null),
                IsVisible = true,
            };
            // Where the desktop passes a click on, it toggles the panel; where a
            // click only ever opens the menu (GNOME's AppIndicator), "Open" does.
            _tray.Clicked += (_, _) => Panel().Toggle(null);
            TrayIcon.SetIcons(this, [_tray]);
        }
        if (_tray.IsVisible != TrayWanted) _tray.IsVisible = TrayWanted;

        if (_trayUpdate != null)
        {
            var ready = Updater.Current.State == Updater.Phase.Ready;
            _trayUpdate.IsVisible = ready;
            if (ready) _trayUpdate.Header = $"Restart to update ({Updater.Current.Target})";
        }

        // The combined level, or with Settings › Top bar on limits the closest
        // to running out, with its provider's mark inside the ring.
        var limit = Status.ForTray(_model);
        var percent = limit?.Window.RemainingPercent ?? Status.Headline(_model);
        var drawn = $"{(percent is { } p ? MathF.Round(p) : -1)}/{limit?.Usage.Id}/{Look.Dark}";
        if (drawn != _trayDrawn)
        {
            // Drawn again only when what it shows has moved.
            _trayDrawn = drawn;
            _tray.Icon = TrayArt.Icon(percent, limit is null ? null : ProviderArt.Logo(limit.Usage.Id));
        }
        var closest = limit is null ? "" : $"{limit.Name} {Format.Percent(limit.Window.RemainingPercent!.Value)} left, closest to running out\n";
        _tray.ToolTipText = "usagetop — " + closest + Status.Text(_model);
    }

    // ---- The command line, from another copy ----

    /// <summary>"x,y,width,height" in screen pixels; null for anything else.</summary>
    private static PixelRect? ParseAnchor(string text)
    {
        var parts = text.Trim().Split(',');
        if (parts.Length != 4) return null;
        var numbers = new int[4];
        for (var i = 0; i < 4; i++)
        {
            if (!int.TryParse(parts[i], out numbers[i])) return null;
        }
        return numbers[2] <= 0 || numbers[3] <= 0 ? null : new PixelRect(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    private async Task<string> AnswerAsync(string command)
    {
        if (command.StartsWith("status", StringComparison.Ordinal))
        {
            var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Contains("--refresh", StringComparer.OrdinalIgnoreCase))
            {
                await _model.RefreshAsync(force: true);
            }
        }
        return await Dispatcher.UIThread.InvokeAsync(() => Answer(command));
    }

    private string Answer(string command)
    {
        // A desktop's own bar showing the limits (the GNOME extension, the
        // Plasma widget) says so with --bar: the tray icon would show them twice.
        if (command.StartsWith("status", StringComparison.Ordinal) && command.Contains(" --bar", StringComparison.Ordinal))
        {
            command = command.Replace(" --bar", "", StringComparison.Ordinal);
            _barSeenAt = DateTimeOffset.UtcNow;
            if (_tray is { IsVisible: true }) _tray.IsVisible = false;
        }

        // "toggle --anchor 1800,0,120,29": whatever owns a bar's item says where
        // it is, and the panel opens under it.
        PixelRect? anchor = null;
        var at = command.IndexOf(" --anchor ", StringComparison.Ordinal);
        if (at >= 0)
        {
            anchor = ParseAnchor(command[(at + " --anchor ".Length)..]);
            command = command[..at];
        }

        switch (command)
        {
            case "ping":
                return "pong\n";
            case "show":
                Panel().Reveal(anchor);
                return "";
            case "settings":
                Panel().Reveal(anchor);
                Panel().View.Show(new Pane.Settings());
                return "";
            case "overview":
                Panel().Reveal(anchor);
                Panel().View.Show(new Pane.Overview());
                return "";
            case "hide":
                _panel?.Hide();
                return "";
            case "toggle":
                Panel().Toggle(anchor);
                return "";
            case "refresh":
                _ = _model.RefreshAsync(force: true);
                return "";
            case "reload":
                // The server was set from the command line: read from it now.
                _model.Reload();
                _ = _model.RefreshAsync();
                return "";
            case "quit":
                Dispatcher.UIThread.Post(Quit);
                return "";
            case "update":
                if (!Updater.Current.IsInstalled) return (Updater.Current.OffReason ?? "Updates are off.") + "\n";
                if (Updater.Current.State == Updater.Phase.Ready) return $"usagetop {Updater.Current.Target} is ready; open Settings or quit to apply.\n";
                _ = Updater.Current.CheckAsync();
                return "Checking for updates…\n";
            case "update-status":
                return Updater.Current.State switch
                {
                    Updater.Phase.Off => "off\n",
                    Updater.Phase.Waiting => "waiting\n",
                    Updater.Phase.Checking => "checking\n",
                    Updater.Phase.UpToDate => "up-to-date\n",
                    Updater.Phase.Downloading => $"downloading {Updater.Current.Target} {Updater.Current.Progress}%\n",
                    Updater.Phase.Ready => $"ready {Updater.Current.Target}\n",
                    _ => $"failed {Updater.Current.Failure}\n",
                };
            case "status":
                return Status.Text(_model) + "\n";
            case "status --waybar":
                return Status.Waybar(_model) + "\n";
            case "status --genmon":
                return Status.Genmon(_model) + "\n";
            case var s when s.StartsWith("status ", StringComparison.Ordinal):
                var opts = Status.ParseOptions(s["status ".Length..]);
                return (opts.Json ? Status.AsJson(_model, opts) : Status.CompactText(_model, opts)) + "\n";
            default:
                return $"usagetop: unknown command '{command}'\n";
        }
    }
}
