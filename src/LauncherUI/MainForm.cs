using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BlackBeaconLauncher;

public sealed class MainForm : Form
{
    private const int WmNclButtonDown = 0xA1;
    private const int HtCaption = 0x2;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private enum PrimaryActionMode
    {
        Play,
        UpdateGame,
        UpdateLauncher,
        SetupGame,
        Busy,
        RetryUpdate
    }

    // What the Cerulean Eternity update check found last, or null when none was made or the kit has no updater. Every update is mandatory,
    // so while this says "available" the game cannot be started from here (the same rule as the phone versions).
    private CeUpdateStatus? _ceUpdate;

    private readonly string _rootDir;
    private readonly string _configPath;
    private readonly string _launcherVersion;

    private LauncherConfig _config = new();
    private LocalVersionState _localState = new();
    private RemoteManifest? _latestManifest;
    private UpdateCheckResult? _lastCheck;
    private Image? _customBanner;

    private bool _isBusy;
    private bool _isInstalling;
    private PrimaryActionMode _actionMode = PrimaryActionMode.Play;
    private CancellationTokenSource? _updateCts;

    // Top bar
    private readonly Panel _topBar = new();
    private readonly NavTabButton _tabHome = new();
    private readonly NavTabButton _tabSetup = new();
    private readonly NavTabButton _tabSettings = new();
    private readonly NavTabButton _tabNews = new();
    private readonly WindowGlyphButton _btnMin = new();
    private readonly WindowGlyphButton _btnClose = new();

    // Views
    private readonly Panel _viewHost = new();
    private readonly Panel _homeView = new();
    private readonly Panel _setupView = new();
    private readonly Panel _settingsView = new();
    private readonly Panel _newsView = new();

    // News view controls
    private readonly Label _newsStatus = new();
    private readonly FlatActionButton _btnNewsRefresh = new();
    private readonly FlatActionButton _btnNewsGitHub = new();
    private readonly RichTextBox _newsBox = new();
    private bool _newsLoadedOnce = false;
    private bool _newsLoading = false;

    // Home view controls
    private readonly Label _homeGameCurrent = new();
    private readonly Label _homeGameLatest = new();
    private readonly Label _homeLauncherCurrent = new();
    private readonly Label _homeLauncherLatest = new();
    private readonly Label _homeNotes = new();
    private readonly Label _homeStatus = new();
    private readonly Label _homeMeta = new();
    private readonly HairlineProgressBar _homeProgress = new();
    private readonly FlatActionButton _primaryBtn = new();
    private readonly FlatActionButton _secondaryPlayBtn = new();
    private readonly CheckBox _chkHomeDebug = new();
    private readonly CheckBox _chkHomeDx11 = new();
    private bool _syncingLaunchChecks = false;
    private readonly LinkLabel _checkNowLink = new();
    private readonly LinkLabel _releasesLink = new();

    // Setup view controls (full original installer)
    private readonly TextBox _apkBox = new();
    private readonly TextBox _cdnBox = new();
    private readonly TextBox _criBox = new();
    private readonly TextBox _outBox = new();
    private readonly Label _cdnStatus = new();
    private readonly Label _criStatus = new();
    private readonly FlatActionButton _installBtn = new();
    private readonly FlatActionButton _depsBtn = new();
    private readonly FlatActionButton _exportLogBtn = new();
    private readonly HairlineProgressBar _setupProgress = new();
    private readonly TextBox _logBox = new();
    private readonly FlatActionButton[] _browseBtns = new FlatActionButton[4];

    // Settings view controls
    private readonly CheckBox _chkAutoUpdate = new();
    private readonly CheckBox _chkCloseOnLaunch = new();
    private readonly CheckBox _chkDebugLaunch = new();
    private readonly FlatActionButton _btnRepair = new();
    private readonly FlatActionButton _btnCheckSettings = new();
    private readonly FlatActionButton _btnOpenGameDir = new();
    private readonly FlatActionButton _btnOpenLogsDir = new();
    private readonly FlatActionButton _btnOpenReleases = new();

    public MainForm()
    {
        _rootDir = ResolveRepoRoot();
        _configPath = Path.Combine(_rootDir, "launcher_config.json");
        _launcherVersion = UpdateService.GetCurrentLauncherVersion();

        Text = "Black Beacon — Monolith Launcher";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1080, 640);
        MinimumSize = new Size(920, 560);
        BackColor = Theme.BgBase;
        ForeColor = Theme.TextPrimary;
        Font = Theme.UI(9.5f);
        DoubleBuffered = true;

        LoadConfig();
        _localState = UpdateService.ReadLocalVersionState(_rootDir, GetGameDir(), _config.InstalledGameVersion);
        TryLoadCustomBanner();

        BuildTopBar();
        BuildHomeView();
        BuildSetupView();
        BuildSettingsView();
        BuildNewsView();

        _viewHost.Size = new Size(1080, 598);
        _viewHost.Dock = DockStyle.Fill;
        _viewHost.BackColor = Theme.BgBase;
        _viewHost.Controls.Add(_homeView);
        _viewHost.Controls.Add(_setupView);
        _viewHost.Controls.Add(_settingsView);
        _viewHost.Controls.Add(_newsView);

        Controls.Add(_viewHost);
        Controls.Add(_topBar);

        SwitchTab(0);
        ApplyConfigToControls();
        UpdateCdnStatus();
        UpdateCriwareStatus();
        RefreshVersionLabels();
        UpdateActionState();

        Shown += async (_, _) =>
        {
            CheckDependencies(showPopupAlways: false);
            await CheckUpdatesAsync(allowAutoTrigger: true);
        };

        FormClosing += (_, _) =>
        {
            try { _updateCts?.Cancel(); } catch { }
            _customBanner?.Dispose();
            SaveConfig();
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.Border, 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    private string GetGameDir()
    {
        string raw = string.IsNullOrWhiteSpace(_outBox.Text) ? _config.OutPath : _outBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return Path.Combine(_rootDir, "Game");
        return raw;
    }

    private bool IsGameInstalled() => File.Exists(Path.Combine(GetGameDir(), "BBWinHost.exe"));

    private static string ResolveRepoRoot()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (File.Exists(Path.Combine(baseDir, "scripts", "install.py")))
            return baseDir;
        DirectoryInfo? cur = new DirectoryInfo(baseDir);
        for (int i = 0; i < 5 && cur != null; i++, cur = cur.Parent)
        {
            if (File.Exists(Path.Combine(cur.FullName, "scripts", "install.py")))
                return cur.FullName;
        }
        return baseDir;
    }

    private void TryLoadCustomBanner()
    {
        foreach (string name in new[] { "banner.png", "bg.png", "bg.jpg", "banner.jpg" })
        {
            string p = Path.Combine(_rootDir, name);
            if (!File.Exists(p)) continue;
            try
            {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read);
                _customBanner = Image.FromStream(fs);
                return;
            }
            catch { }
        }
    }

    private void EnableDrag(Control c)
    {
        c.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, WmNclButtonDown, new IntPtr(HtCaption), IntPtr.Zero);
        };
    }

    private void BuildTopBar()
    {
        _topBar.Dock = DockStyle.Top;
        _topBar.Height = 42;
        _topBar.BackColor = Theme.BgBase;
        _topBar.Padding = new Padding(16, 0, 0, 0);
        _topBar.Paint += (_, e) =>
        {
            using var line = new Pen(Theme.Border, 1f);
            e.Graphics.DrawLine(line, 0, _topBar.Height - 1, _topBar.Width, _topBar.Height - 1);
        };

        var iconBox = new PictureBox
        {
            Size = new Size(18, 18),
            Location = new Point(16, 12),
            SizeMode = PictureBoxSizeMode.Zoom,
            Image = Icon?.ToBitmap()
        };
        var brand = new Label
        {
            Text = "BLACK BEACON",
            Font = Theme.UI(9f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            Location = new Point(42, 13),
            AutoSize = true
        };
        var tag = new Label
        {
            Text = "PC HOST",
            Font = Theme.UI(7.5f, FontStyle.Bold),
            ForeColor = Theme.Accent,
            Location = new Point(146, 15),
            AutoSize = true
        };

        _tabHome.Text = "HOME";
        _tabHome.Location = new Point(250, 0);
        _tabHome.Click += (_, _) => SwitchTab(0);

        _tabSetup.Text = "SETUP";
        _tabSetup.Location = new Point(342, 0);
        _tabSetup.Click += (_, _) => SwitchTab(1);

        _tabSettings.Text = "SETTINGS";
        _tabSettings.Location = new Point(434, 0);
        _tabSettings.Click += (_, _) => SwitchTab(2);

        _tabNews.Text = "NEWS";
        _tabNews.Location = new Point(526, 0);
        _tabNews.Click += (_, _) => SwitchTab(3);

        _btnClose.Text = "\u00D7";
        _btnClose.IsDanger = true;
        _btnClose.Dock = DockStyle.Right;
        _btnClose.Click += (_, _) => Close();

        _btnMin.Text = "\u2014";
        _btnMin.Dock = DockStyle.Right;
        _btnMin.Click += (_, _) => WindowState = FormWindowState.Minimized;

        _topBar.Controls.Add(iconBox);
        _topBar.Controls.Add(brand);
        _topBar.Controls.Add(tag);
        _topBar.Controls.Add(_tabHome);
        _topBar.Controls.Add(_tabSetup);
        _topBar.Controls.Add(_tabSettings);
        _topBar.Controls.Add(_tabNews);
        _topBar.Controls.Add(_btnMin);
        _topBar.Controls.Add(_btnClose);

        EnableDrag(_topBar);
        EnableDrag(brand);
        EnableDrag(tag);
        EnableDrag(iconBox);
    }

    private void SwitchTab(int index)
    {
        _homeView.Visible = index == 0;
        _setupView.Visible = index == 1;
        _settingsView.Visible = index == 2;
        _newsView.Visible = index == 3;

        _tabHome.Active = index == 0;
        _tabSetup.Active = index == 1;
        _tabSettings.Active = index == 2;
        _tabNews.Active = index == 3;

        if (index == 0)
        {
            RefreshVersionLabels();
            UpdateActionState();
        }
        else if (index == 3 && !_newsLoadedOnce && !_newsLoading)
        {
            _ = LoadNewsAsync();
        }
    }

    private void BuildHomeView()
    {
        _homeView.Size = new Size(1080, 598);
        _homeView.Dock = DockStyle.Fill;
        _homeView.BackColor = Theme.BgBase;

        var stage = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.BgBase
        };
        stage.Paint += PaintHomeStage;

        // Editorial left stack
        var eyebrow = new Label
        {
            Text = "MONOLITH  \u00B7  WINHOST",
            Font = Theme.UI(8.25f, FontStyle.Bold),
            ForeColor = Theme.Accent,
            BackColor = Color.Transparent,
            Location = new Point(56, 76),
            AutoSize = true
        };

        var title = new Label
        {
            Text = "Black Beacon",
            Font = Theme.UI(36f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            BackColor = Color.Transparent,
            Location = new Point(50, 98),
            AutoSize = true
        };

        var subtitle = new Label
        {
            Text = "Native Windows x64 client  \u00B7  OpenGL ES 3  \u00B7  Automatic patch delivery",
            Font = Theme.UI(10.5f),
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent,
            Location = new Point(56, 166),
            AutoSize = true
        };

        // Compact matte version card
        var versionCard = new Panel
        {
            Location = new Point(56, 224),
            Size = new Size(470, 118),
            BackColor = Color.FromArgb(228, 21, 23, 28)
        };
        versionCard.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, versionCard.Width - 1, versionCard.Height - 1);
            e.Graphics.DrawLine(pen, 18, 60, versionCard.Width - 18, 60);
        };

        var hdrGame = new Label
        {
            Text = "GAME CLIENT",
            Font = Theme.UI(7.75f, FontStyle.Bold),
            ForeColor = Theme.TextDim,
            Location = new Point(18, 12),
            AutoSize = true
        };
        _checkNowLink.Text = "Check now";
        _checkNowLink.Font = Theme.UI(8.25f);
        _checkNowLink.LinkColor = Theme.Accent;
        _checkNowLink.ActiveLinkColor = Theme.AccentHover;
        _checkNowLink.VisitedLinkColor = Theme.Accent;
        _checkNowLink.LinkBehavior = LinkBehavior.HoverUnderline;
        _checkNowLink.Location = new Point(386, 11);
        _checkNowLink.AutoSize = true;
        _checkNowLink.LinkClicked += async (_, _) =>
        {
            if (!_isBusy && !_isInstalling)
                await CheckUpdatesAsync(allowAutoTrigger: false);
        };

        _homeGameCurrent.Location = new Point(18, 32);
        _homeGameCurrent.AutoSize = true;
        _homeGameCurrent.Font = Theme.UI(9.75f, FontStyle.Bold);
        _homeGameCurrent.ForeColor = Theme.TextPrimary;

        _homeGameLatest.Location = new Point(216, 32);
        _homeGameLatest.AutoSize = true;
        _homeGameLatest.Font = Theme.UI(9.75f);
        _homeGameLatest.ForeColor = Theme.TextSecondary;

        var hdrLauncher = new Label
        {
            Text = "LAUNCHER",
            Font = Theme.UI(7.75f, FontStyle.Bold),
            ForeColor = Theme.TextDim,
            Location = new Point(18, 70),
            AutoSize = true
        };
        _homeLauncherCurrent.Location = new Point(18, 89);
        _homeLauncherCurrent.AutoSize = true;
        _homeLauncherCurrent.Font = Theme.UI(9.5f, FontStyle.Bold);
        _homeLauncherCurrent.ForeColor = Theme.TextPrimary;

        _homeLauncherLatest.Location = new Point(216, 89);
        _homeLauncherLatest.AutoSize = true;
        _homeLauncherLatest.Font = Theme.UI(9.5f);
        _homeLauncherLatest.ForeColor = Theme.TextSecondary;

        versionCard.Controls.Add(hdrGame);
        versionCard.Controls.Add(_checkNowLink);
        versionCard.Controls.Add(_homeGameCurrent);
        versionCard.Controls.Add(_homeGameLatest);
        versionCard.Controls.Add(hdrLauncher);
        versionCard.Controls.Add(_homeLauncherCurrent);
        versionCard.Controls.Add(_homeLauncherLatest);

        // Concise release notes block
        var notesHeader = new Label
        {
            Text = "LATEST RELEASE NOTES",
            Font = Theme.UI(7.75f, FontStyle.Bold),
            ForeColor = Theme.TextDim,
            BackColor = Color.Transparent,
            Location = new Point(56, 366),
            AutoSize = true
        };

        _homeNotes.Text = "Checking GitHub Releases for updates...";
        _homeNotes.Font = Theme.UI(9.25f);
        _homeNotes.ForeColor = Theme.TextSecondary;
        _homeNotes.BackColor = Color.Transparent;
        _homeNotes.Location = new Point(56, 388);
        _homeNotes.Size = new Size(470, 56);

        _releasesLink.Text = "Open releases page \u2197";
        _releasesLink.Font = Theme.UI(8.5f);
        _releasesLink.LinkColor = Theme.TextSecondary;
        _releasesLink.ActiveLinkColor = Theme.Accent;
        _releasesLink.VisitedLinkColor = Theme.TextSecondary;
        _releasesLink.LinkBehavior = LinkBehavior.HoverUnderline;
        _releasesLink.BackColor = Color.Transparent;
        _releasesLink.Location = new Point(56, 448);
        _releasesLink.AutoSize = true;
        _releasesLink.LinkClicked += (_, _) => OpenUrl(UpdateService.ReleasesUrl);

        stage.Controls.Add(eyebrow);
        stage.Controls.Add(title);
        stage.Controls.Add(subtitle);
        stage.Controls.Add(versionCard);
        stage.Controls.Add(notesHeader);
        stage.Controls.Add(_homeNotes);
        stage.Controls.Add(_releasesLink);

        // Bottom docked action rail
        var rail = new Panel
        {
            Dock = DockStyle.Bottom,
            Size = new Size(1080, 118),
            BackColor = Theme.BgSurface
        };
        rail.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, rail.Width, 0);
        };

        // Right column: checkboxes + primary button stacked flush on the same left edge
        var rightCol = new Panel
        {
            Dock = DockStyle.Right,
            Width = 290,
            BackColor = Theme.BgSurface
        };

        _chkHomeDebug.Text = "Launch with Debug";
        _chkHomeDebug.Font = Theme.UI(8.5f);
        _chkHomeDebug.ForeColor = Theme.TextPrimary;
        _chkHomeDebug.BackColor = Theme.BgSurface;
        _chkHomeDebug.AutoSize = false;
        _chkHomeDebug.CheckAlign = ContentAlignment.MiddleLeft;
        _chkHomeDebug.TextAlign = ContentAlignment.MiddleLeft;
        _chkHomeDebug.Size = new Size(240, 20);
        _chkHomeDebug.Location = new Point(0, 12);
        _chkHomeDebug.Cursor = Cursors.Hand;
        _chkHomeDebug.CheckedChanged += (_, _) =>
        {
            if (_syncingLaunchChecks) return;
            _syncingLaunchChecks = true;
            _config.LaunchDebug = _chkHomeDebug.Checked;
            _chkDebugLaunch.Checked = _chkHomeDebug.Checked;
            _syncingLaunchChecks = false;
            SaveConfig();
        };

        _chkHomeDx11.Text = "Launch with DirectX 11 (Experimental)";
        _chkHomeDx11.Font = Theme.UI(8.5f);
        _chkHomeDx11.ForeColor = Theme.TextPrimary;
        _chkHomeDx11.BackColor = Theme.BgSurface;
        _chkHomeDx11.AutoSize = false;
        _chkHomeDx11.CheckAlign = ContentAlignment.MiddleLeft;
        _chkHomeDx11.TextAlign = ContentAlignment.MiddleLeft;
        _chkHomeDx11.Size = new Size(240, 20);
        _chkHomeDx11.Location = new Point(0, 34);
        _chkHomeDx11.Cursor = Cursors.Hand;
        _chkHomeDx11.CheckedChanged += (_, _) =>
        {
            if (_syncingLaunchChecks) return;
            _config.LaunchDirectX11 = _chkHomeDx11.Checked;
            SaveConfig();
        };

        _primaryBtn.Text = "PLAY";
        _primaryBtn.IsPrimary = true;
        _primaryBtn.Size = new Size(236, 44);
        _primaryBtn.Location = new Point(0, 58);
        _primaryBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        _primaryBtn.Click += async (_, _) => await HandlePrimaryActionAsync();

        rightCol.Controls.Add(_chkHomeDebug);
        rightCol.Controls.Add(_chkHomeDx11);
        rightCol.Controls.Add(_primaryBtn);

        // Left column: status, meta, and progress bar (fills remaining width cleanly)
        var leftCol = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.BgSurface
        };

        _homeStatus.Text = "Initializing...";
        _homeStatus.Font = Theme.UI(9.5f, FontStyle.Bold);
        _homeStatus.ForeColor = Theme.TextPrimary;
        _homeStatus.Location = new Point(56, 36);
        _homeStatus.AutoSize = true;

        _homeMeta.Text = $"Repo: {UpdateService.RepoSlug}";
        _homeMeta.Font = Theme.UI(8.5f);
        _homeMeta.ForeColor = Theme.TextSecondary;
        _homeMeta.Location = new Point(56, 60);
        _homeMeta.Size = new Size(leftCol.Width - 88, 18);
        _homeMeta.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _homeProgress.Location = new Point(56, 86);
        _homeProgress.Size = new Size(leftCol.Width - 88, 3);
        _homeProgress.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        leftCol.Controls.Add(_homeStatus);
        leftCol.Controls.Add(_homeMeta);
        leftCol.Controls.Add(_homeProgress);
        leftCol.Resize += (_, _) =>
        {
            int w = Math.Max(120, leftCol.ClientSize.Width - 96);
            _homeMeta.Width = w;
            _homeProgress.Width = w;
        };

        rail.Controls.Add(leftCol);
        rail.Controls.Add(rightCol);

        _homeView.Controls.Add(stage);
        _homeView.Controls.Add(rail);
    }

    private void PaintHomeStage(object? sender, PaintEventArgs e)
    {
        if (sender is not Control c) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (_customBanner != null)
        {
            // Cover-fit custom banner image
            float scale = Math.Max((float)c.Width / _customBanner.Width, (float)c.Height / _customBanner.Height);
            int w = (int)(_customBanner.Width * scale);
            int h = (int)(_customBanner.Height * scale);
            int x = (c.Width - w) / 2;
            int y = (c.Height - h) / 2;
            g.DrawImage(_customBanner, x, y, w, h);

            // Editorial dark scrim from left/bottom so text remains crisp
            using var leftScrim = new LinearGradientBrush(
                new Rectangle(0, 0, (int)(c.Width * 0.72f), c.Height),
                Color.FromArgb(245, 14, 15, 18),
                Color.FromArgb(30, 14, 15, 18),
                LinearGradientMode.Horizontal);
            g.FillRectangle(leftScrim, 0, 0, (int)(c.Width * 0.72f), c.Height);

            using var bottomScrim = new LinearGradientBrush(
                new Rectangle(0, (int)(c.Height * 0.55f), c.Width, (int)(c.Height * 0.45f) + 1),
                Color.FromArgb(0, 14, 15, 18),
                Color.FromArgb(230, 14, 15, 18),
                LinearGradientMode.Vertical);
            g.FillRectangle(bottomScrim, 0, (int)(c.Height * 0.55f), c.Width, (int)(c.Height * 0.45f) + 1);
            return;
        }

        // Restrained geometric Monolith motif (no neon glow, pure dark architectural lines)
        using (var grad = new LinearGradientBrush(
                   c.ClientRectangle,
                   Color.FromArgb(14, 15, 18),
                   Color.FromArgb(22, 24, 30),
                   LinearGradientMode.ForwardDiagonal))
        {
            g.FillRectangle(grad, c.ClientRectangle);
        }

        float cx = c.Width * 0.78f;
        float cy = c.Height * 0.48f;

        using (var ringPen = new Pen(Color.FromArgb(26, 200, 169, 106), 1f))
        {
            foreach (float r in new[] { 120f, 190f, 270f, 360f })
                g.DrawEllipse(ringPen, cx - r, cy - r, r * 2, r * 2);
        }

        using (var gridPen = new Pen(Color.FromArgb(18, 236, 232, 225), 1f))
        {
            g.DrawLine(gridPen, cx, 0, cx, c.Height);
            g.DrawLine(gridPen, cx - 360, cy, c.Width, cy);
        }

        // Subtle diamond / monolith silhouette on the right
        var pts = new[]
        {
            new PointF(cx, cy - 150),
            new PointF(cx + 88, cy),
            new PointF(cx, cy + 150),
            new PointF(cx - 88, cy)
        };
        using (var fill = new SolidBrush(Color.FromArgb(18, 200, 169, 106)))
            g.FillPolygon(fill, pts);
        using (var edge = new Pen(Color.FromArgb(72, 200, 169, 106), 1.25f))
            g.DrawPolygon(edge, pts);
    }

    private void BuildSetupView()
    {
        _setupView.Size = new Size(1080, 598);
        _setupView.Dock = DockStyle.Fill;
        _setupView.BackColor = Theme.BgBase;
        _setupView.Padding = new Padding(36, 24, 36, 24);

        var title = new Label
        {
            Text = "Initial Setup & Installer",
            Font = Theme.UI(16f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            Location = new Point(36, 22),
            AutoSize = true
        };
        var sub = new Label
        {
            Text = "Configure your Cerulean Eternity files and run the native Win64 patcher.",
            ForeColor = Theme.TextSecondary,
            Location = new Point(36, 52),
            AutoSize = true
        };
        _setupView.Controls.Add(title);
        _setupView.Controls.Add(sub);

        int y = 88;
        AddPathRow(0, "PATCHED .APK FILE", _apkBox, y, isFile: true);
        y += 56;
        AddPathRow(1, "PATCHED GAME DATA / CDN FOLDER", _cdnBox, y, isFile: false);

        _cdnStatus.Location = new Point(36, y + 48);
        _cdnStatus.AutoSize = true;
        _cdnStatus.Font = Theme.UI(8.5f);
        _setupView.Controls.Add(_cdnStatus);

        y += 72;
        AddPathRow(2, "CRIWARE WIN64 FOLDER (cri_ware_unity.dll & cri_mana_vpx.dll)", _criBox, y, isFile: false);

        _criStatus.Location = new Point(36, y + 48);
        _criStatus.AutoSize = true;
        _criStatus.Font = Theme.UI(8.5f);
        _setupView.Controls.Add(_criStatus);

        y += 72;
        AddPathRow(3, "TARGET INSTALL DIRECTORY", _outBox, y, isFile: false);
        _outBox.TextChanged += (_, _) =>
        {
            _config.OutPath = _outBox.Text.Trim();
            RefreshVersionLabels();
            UpdateActionState();
        };
        _cdnBox.TextChanged += (_, _) => UpdateCdnStatus();
        _criBox.TextChanged += (_, _) => UpdateCriwareStatus();

        y += 66;
        _installBtn.Text = "INSTALL / UPDATE";
        _installBtn.IsPrimary = true;
        _installBtn.Size = new Size(180, 36);
        _installBtn.Location = new Point(36, y);
        _installBtn.Font = Theme.UI(9f, FontStyle.Bold);
        _installBtn.Click += async (_, _) => await RunInstallAsync();

        _depsBtn.Text = "CHECK DEPS";
        _depsBtn.IsPrimary = false;
        _depsBtn.Size = new Size(124, 36);
        _depsBtn.Location = new Point(226, y);
        _depsBtn.Font = Theme.UI(8.75f, FontStyle.Bold);
        _depsBtn.Click += (_, _) => CheckDependencies(showPopupAlways: true);

        _exportLogBtn.Text = "EXPORT LOG";
        _exportLogBtn.IsPrimary = false;
        _exportLogBtn.Size = new Size(124, 36);
        _exportLogBtn.Location = new Point(360, y);
        _exportLogBtn.Font = Theme.UI(8.75f, FontStyle.Bold);
        _exportLogBtn.Click += (_, _) => ExportLog();

        _setupView.Controls.Add(_installBtn);
        _setupView.Controls.Add(_depsBtn);
        _setupView.Controls.Add(_exportLogBtn);

        y += 48;
        _setupProgress.Location = new Point(36, y);
        _setupProgress.Size = new Size(_setupView.ClientSize.Width - 72, 3);
        _setupProgress.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _setupView.Controls.Add(_setupProgress);

        y += 14;
        _logBox.Location = new Point(36, y);
        _logBox.Size = new Size(_setupView.ClientSize.Width - 72, _setupView.ClientSize.Height - y - 24);
        _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.BackColor = Theme.BgInput;
        _logBox.ForeColor = Color.FromArgb(204, 210, 222);
        _logBox.BorderStyle = BorderStyle.FixedSingle;
        _logBox.Font = Theme.Mono(8.75f);
        _setupView.Controls.Add(_logBox);
    }

    private void AddPathRow(int idx, string labelText, TextBox box, int y, bool isFile)
    {
        var lbl = new Label
        {
            Text = labelText,
            ForeColor = Theme.TextDim,
            Font = Theme.UI(7.75f, FontStyle.Bold),
            Location = new Point(36, y),
            AutoSize = true
        };

        box.Location = new Point(36, y + 18);
        box.Size = new Size(_setupView.ClientSize.Width - 174, 26);
        box.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        box.BackColor = Theme.BgInput;
        box.ForeColor = Theme.TextPrimary;
        box.BorderStyle = BorderStyle.FixedSingle;
        box.Font = Theme.UI(9.25f);

        var btn = new FlatActionButton
        {
            Text = "BROWSE",
            IsPrimary = false,
            Font = Theme.UI(8f, FontStyle.Bold),
            Size = new Size(94, 25),
            Location = new Point(_setupView.ClientSize.Width - 130, y + 18),
            Anchor = AnchorStyles.Top | AnchorStyles.Right
        };
        btn.Click += (_, _) =>
        {
            if (isFile)
            {
                using var dlg = new OpenFileDialog
                {
                    Title = labelText,
                    Filter = "APK Files (*.apk)|*.apk|All Files (*.*)|*.*"
                };
                if (!string.IsNullOrWhiteSpace(box.Text) && File.Exists(box.Text))
                    dlg.InitialDirectory = Path.GetDirectoryName(box.Text);
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    box.Text = dlg.FileName;
            }
            else
            {
                using var dlg = new FolderBrowserDialog { Description = labelText };
                if (!string.IsNullOrWhiteSpace(box.Text) && Directory.Exists(box.Text))
                    dlg.SelectedPath = box.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    box.Text = dlg.SelectedPath;
            }
        };

        _browseBtns[idx] = btn;
        _setupView.Controls.Add(lbl);
        _setupView.Controls.Add(box);
        _setupView.Controls.Add(btn);
    }

    private void BuildSettingsView()
    {
        _settingsView.Size = new Size(1080, 598);
        _settingsView.Dock = DockStyle.Fill;
        _settingsView.BackColor = Theme.BgBase;

        var title = new Label
        {
            Text = "Settings & Maintenance",
            Font = Theme.UI(16f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            Location = new Point(44, 34),
            AutoSize = true
        };
        var sub = new Label
        {
            Text = "Control update behavior, runtime verification, and quick folders.",
            ForeColor = Theme.TextSecondary,
            Location = new Point(44, 66),
            AutoSize = true
        };

        var cardPrefs = new Panel
        {
            Location = new Point(44, 110),
            Size = new Size(560, 148),
            BackColor = Theme.BgSurface
        };
        cardPrefs.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, cardPrefs.Width - 1, cardPrefs.Height - 1);
        };

        var lblPrefs = new Label
        {
            Text = "UPDATES & LAUNCH",
            Font = Theme.UI(7.75f, FontStyle.Bold),
            ForeColor = Theme.TextDim,
            Location = new Point(22, 16),
            AutoSize = true
        };

        StyleCheckbox(_chkAutoUpdate, "Automatically download & apply game updates on launch", 22, 44);
        _chkAutoUpdate.CheckedChanged += (_, _) => { _config.AutoUpdateGame = _chkAutoUpdate.Checked; SaveConfig(); };

        StyleCheckbox(_chkCloseOnLaunch, "Close launcher after starting Black Beacon", 22, 76);
        _chkCloseOnLaunch.CheckedChanged += (_, _) => { _config.CloseOnLaunch = _chkCloseOnLaunch.Checked; SaveConfig(); };

        StyleCheckbox(_chkDebugLaunch, "Default PLAY button to Debug mode (enables F3 overlay)", 22, 108);
        _chkDebugLaunch.CheckedChanged += (_, _) =>
        {
            if (_syncingLaunchChecks) return;
            _syncingLaunchChecks = true;
            _config.LaunchDebug = _chkDebugLaunch.Checked;
            _chkHomeDebug.Checked = _chkDebugLaunch.Checked;
            _syncingLaunchChecks = false;
            SaveConfig();
        };

        cardPrefs.Controls.Add(lblPrefs);
        cardPrefs.Controls.Add(_chkAutoUpdate);
        cardPrefs.Controls.Add(_chkCloseOnLaunch);
        cardPrefs.Controls.Add(_chkDebugLaunch);

        var cardTools = new Panel
        {
            Location = new Point(44, 282),
            Size = new Size(560, 164),
            BackColor = Theme.BgSurface
        };
        cardTools.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, cardTools.Width - 1, cardTools.Height - 1);
        };

        var lblTools = new Label
        {
            Text = "MAINTENANCE",
            Font = Theme.UI(7.75f, FontStyle.Bold),
            ForeColor = Theme.TextDim,
            Location = new Point(22, 16),
            AutoSize = true
        };

        _btnCheckSettings.Text = "CHECK FOR UPDATES";
        _btnCheckSettings.IsPrimary = false;
        _btnCheckSettings.Font = Theme.UI(8.5f, FontStyle.Bold);
        _btnCheckSettings.Size = new Size(246, 38);
        _btnCheckSettings.Location = new Point(22, 44);
        _btnCheckSettings.Click += async (_, _) =>
        {
            SwitchTab(0);
            await CheckUpdatesAsync(allowAutoTrigger: false);
        };

        _btnRepair.Text = "REPAIR RUNTIME PATCH";
        _btnRepair.IsPrimary = false;
        _btnRepair.Font = Theme.UI(8.5f, FontStyle.Bold);
        _btnRepair.Size = new Size(246, 38);
        _btnRepair.Location = new Point(288, 44);
        _btnRepair.Click += async (_, _) =>
        {
            SwitchTab(0);
            await RunGameUpdateAsync(forceRepair: true);
        };

        _btnOpenGameDir.Text = "OPEN GAME FOLDER";
        _btnOpenGameDir.IsPrimary = false;
        _btnOpenGameDir.Font = Theme.UI(8.5f, FontStyle.Bold);
        _btnOpenGameDir.Size = new Size(162, 36);
        _btnOpenGameDir.Location = new Point(22, 98);
        _btnOpenGameDir.Click += (_, _) => OpenFolder(GetGameDir());

        _btnOpenLogsDir.Text = "OPEN LOGS FOLDER";
        _btnOpenLogsDir.IsPrimary = false;
        _btnOpenLogsDir.Font = Theme.UI(8.5f, FontStyle.Bold);
        _btnOpenLogsDir.Size = new Size(162, 36);
        _btnOpenLogsDir.Location = new Point(198, 98);
        _btnOpenLogsDir.Click += (_, _) => OpenFolder(GetLogsDir());

        _btnOpenReleases.Text = "GITHUB RELEASES";
        _btnOpenReleases.IsPrimary = false;
        _btnOpenReleases.Font = Theme.UI(8.5f, FontStyle.Bold);
        _btnOpenReleases.Size = new Size(160, 36);
        _btnOpenReleases.Location = new Point(374, 98);
        _btnOpenReleases.Click += (_, _) => OpenUrl(UpdateService.ReleasesUrl);

        cardTools.Controls.Add(lblTools);
        cardTools.Controls.Add(_btnCheckSettings);
        cardTools.Controls.Add(_btnRepair);
        cardTools.Controls.Add(_btnOpenGameDir);
        cardTools.Controls.Add(_btnOpenLogsDir);
        cardTools.Controls.Add(_btnOpenReleases);

        var footer = new Label
        {
            Text = $"Monolith-WinHost Launcher v{_launcherVersion}  \u00B7  {UpdateService.RepoUrl}",
            Font = Theme.UI(8.5f),
            ForeColor = Theme.TextDim,
            Location = new Point(44, 474),
            AutoSize = true
        };

        _settingsView.Controls.Add(title);
        _settingsView.Controls.Add(sub);
        _settingsView.Controls.Add(cardPrefs);
        _settingsView.Controls.Add(cardTools);
        _settingsView.Controls.Add(footer);
    }

    private void StyleCheckbox(CheckBox cb, string text, int x, int y)
    {
        cb.Text = text;
        cb.ForeColor = Theme.TextPrimary;
        cb.BackColor = Theme.BgSurface;
        cb.Font = Theme.UI(9.25f);
        cb.Location = new Point(x, y);
        cb.AutoSize = true;
    }

    private void RefreshVersionLabels()
    {
        string localGame = IsGameInstalled()
            ? (string.IsNullOrWhiteSpace(_localState.GameVersion) ? "Installed" : _localState.GameVersion)
            : "Not installed";

        _homeGameCurrent.Text = $"Current: {localGame}";
        _homeLauncherCurrent.Text = $"Current: v{_launcherVersion}";

        if (_lastCheck == null)
        {
            _homeGameLatest.Text = "Latest: Checking...";
            _homeGameLatest.ForeColor = Theme.TextSecondary;
            _homeLauncherLatest.Text = "Latest: Checking...";
            _homeLauncherLatest.ForeColor = Theme.TextSecondary;
            return;
        }

        if (!_lastCheck.Online || _lastCheck.Manifest == null)
        {
            _homeGameLatest.Text = "Latest: Offline";
            _homeGameLatest.ForeColor = Theme.TextDim;
            _homeLauncherLatest.Text = "Latest: Offline";
            _homeLauncherLatest.ForeColor = Theme.TextDim;
            return;
        }

        string remoteGame = _lastCheck.Manifest.Game?.Version ?? "";
        string remoteLauncher = _lastCheck.Manifest.Launcher?.Version ?? "";

        if (_lastCheck.GameUpdateAvailable)
        {
            _homeGameLatest.Text = $"Latest: {remoteGame} (update)";
            _homeGameLatest.ForeColor = Theme.Accent;
        }
        else if (!string.IsNullOrWhiteSpace(remoteGame))
        {
            _homeGameLatest.Text = $"Latest: {remoteGame} (up to date)";
            _homeGameLatest.ForeColor = Theme.Ok;
        }
        else
        {
            _homeGameLatest.Text = "Latest: \u2014";
            _homeGameLatest.ForeColor = Theme.TextSecondary;
        }

        if (_lastCheck.LauncherUpdateAvailable)
        {
            _homeLauncherLatest.Text = $"Latest: v{remoteLauncher} (update)";
            _homeLauncherLatest.ForeColor = Theme.Accent;
        }
        else if (!string.IsNullOrWhiteSpace(remoteLauncher))
        {
            _homeLauncherLatest.Text = $"Latest: v{remoteLauncher} (up to date)";
            _homeLauncherLatest.ForeColor = Theme.Ok;
        }
        else
        {
            _homeLauncherLatest.Text = "Latest: \u2014";
            _homeLauncherLatest.ForeColor = Theme.TextSecondary;
        }
    }

    private void UpdateActionState()
    {
        bool installed = IsGameInstalled();
        if (_isBusy || _isInstalling)
        {
            _actionMode = PrimaryActionMode.Busy;
            _primaryBtn.Text = _isInstalling ? "INSTALLING..." : "UPDATING...";
            _primaryBtn.Enabled = false;
            _secondaryPlayBtn.Enabled = false;
            _checkNowLink.Enabled = false;
            return;
        }

        _checkNowLink.Enabled = true;

        if (_lastCheck?.LauncherUpdateAvailable == true)
        {
            _actionMode = PrimaryActionMode.UpdateLauncher;
            _primaryBtn.Text = "UPDATE LAUNCHER";
            _primaryBtn.Enabled = true;
            _secondaryPlayBtn.Enabled = false;
            return;
        }

        if (!installed)
        {
            _actionMode = PrimaryActionMode.SetupGame;
            _primaryBtn.Text = "SETUP GAME";
            _primaryBtn.Enabled = true;
            _secondaryPlayBtn.Enabled = false;
            return;
        }

        if (_lastCheck?.GameUpdateAvailable == true)
        {
            _actionMode = PrimaryActionMode.UpdateGame;
            _primaryBtn.Text = "UPDATE GAME";
            _primaryBtn.Enabled = true;
            _secondaryPlayBtn.Enabled = true;
            return;
        }

        if (_ceUpdate?.Available == true)
        {
            _actionMode = PrimaryActionMode.UpdateGame;
            _primaryBtn.Text = "UPDATE GAME";
            _primaryBtn.Enabled = true;
            _secondaryPlayBtn.Enabled = false;
            return;
        }

        _actionMode = PrimaryActionMode.Play;
        _primaryBtn.Text = "PLAY";
        _primaryBtn.Enabled = true;
        _secondaryPlayBtn.Enabled = true;
    }

    private void SetHomeStatus(string status, string meta = "", double progress = -1)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => SetHomeStatus(status, meta, progress));
            return;
        }
        _homeStatus.Text = status;
        if (meta != null) _homeMeta.Text = meta;
        if (progress >= 0) _homeProgress.Value = progress;
    }

    private async Task CheckUpdatesAsync(bool allowAutoTrigger)
    {
        if (_isBusy || _isInstalling) return;

        SetHomeStatus("Checking for updates...", $"Fetching {UpdateService.RepoSlug} latest release manifest", 0);
        _checkNowLink.Enabled = false;

        string currentGame = IsGameInstalled() ? _localState.GameVersion : "";
        var res = await UpdateService.CheckForUpdatesAsync(currentGame, _launcherVersion);
        _lastCheck = res;
        _latestManifest = res.Manifest;

        RefreshVersionLabels();
        UpdateActionState();

        if (!res.Online || res.Manifest == null)
        {
            _homeNotes.Text = "Unable to reach GitHub Releases right now. You can still launch the installed game offline.";
            SetHomeStatus(IsGameInstalled() ? "Offline mode — ready to launch" : "Setup required", res.ErrorMessage, 0);
            return;
        }

        string notes = res.Manifest.Game?.Notes ?? "";
        _homeNotes.Text = string.IsNullOrWhiteSpace(notes)
            ? "No release notes published for this version."
            : notes.Trim();

        if (res.LauncherUpdateAvailable && res.Manifest.Launcher != null)
        {
            if (allowAutoTrigger && UpdateService.WasJustUpdatedLauncher)
            {
                SetHomeStatus(
                    $"Launcher update loop prevented (still v{_launcherVersion} vs v{res.Manifest.Launcher.Version})",
                    "Self-update just restarted, but the binary version did not advance. Click UPDATE LAUNCHER to retry or re-download from GitHub Releases.",
                    0);
                return;
            }
            SetHomeStatus(
                $"Launcher update available (v{_launcherVersion} \u2192 v{res.Manifest.Launcher.Version})",
                "Launcher will update itself and restart automatically.",
                0);
            if (allowAutoTrigger)
                await RunLauncherUpdateAsync();
            return;
        }

        if (!IsGameInstalled())
        {
            SetHomeStatus("Game client not installed yet", "Click SETUP GAME to configure your files and run the installer.", 0);
            return;
        }

        if (res.GameUpdateAvailable && res.Manifest.Game != null)
        {
            string sz = res.Manifest.Game.PatchSize > 0
                ? $" ({UpdateService.FormatBytes(res.Manifest.Game.PatchSize)})"
                : "";
            string curLabel = string.IsNullOrWhiteSpace(currentGame) ? "unknown" : currentGame;
            SetHomeStatus(
                $"Game update available ({curLabel} \u2192 {res.Manifest.Game.Version})",
                $"Patch download{sz}. Click UPDATE GAME to install.",
                0);
            if (allowAutoTrigger && _config.AutoUpdateGame)
                await RunGameUpdateAsync(forceRepair: false);
            return;
        }

        // The game matches the Monolith release, but its files can still be behind the Cerulean Eternity file release, which the Monolith manifest knows nothing about.
        // Without this look the check only ever said "up to date" and a player whose files were behind was refused at login (error 90008) with no update offered.
        await CheckCeUpdateAsync();
        UpdateActionState();
        if (_ceUpdate?.Available == true)
        {
            SetHomeStatus(
                $"Game file update available ({_ceUpdate.Latest})",
                $"{_ceUpdate.Megabytes:0.0} MB. {_ceUpdate.Notes}".Trim(),
                0);
            if (allowAutoTrigger && _config.AutoUpdateGame)
                await RunCeUpdateAsync();
            return;
        }

        SetHomeStatus("Up to date — ready to launch", $"Game: {(_localState.GameVersion.Length > 0 ? _localState.GameVersion : "Installed")}  \u00B7  Launcher: v{_launcherVersion}", 1.0);
    }

    private async Task HandlePrimaryActionAsync()
    {
        switch (_actionMode)
        {
            case PrimaryActionMode.UpdateLauncher:
                await RunLauncherUpdateAsync();
                break;
            case PrimaryActionMode.UpdateGame:
            case PrimaryActionMode.RetryUpdate:
                if (_ceUpdate?.Available == true && _lastCheck?.GameUpdateAvailable != true)
                    await RunCeUpdateAsync();
                else
                    await RunGameUpdateAsync(forceRepair: false);
                break;
            case PrimaryActionMode.SetupGame:
                SwitchTab(1);
                break;
            case PrimaryActionMode.Play:
                if (_config.LaunchDirectX11 && !D3D11Converter.IsReady(GetGameDir()))
                {
                    var answer = MessageBox.Show(
                        this,
                        "DirectX 11 (Experimental) needs a one-time conversion of your installed game files (~3\u20135 minutes). OpenGLES3 will continue to work too.\n\nConvert now?",
                        "DirectX 11 Conversion",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Information);
                    if (answer != DialogResult.Yes)
                        return;

                    _isBusy = true;
                    _updateCts?.Dispose();
                    _updateCts = new CancellationTokenSource();
                    UpdateActionState();
                    try
                    {
                        var toolsRes = await D3D11Converter.EnsureToolsAsync(
                            _rootDir,
                            (msg, pct) => SetHomeStatus("Preparing DirectX 11...", msg, pct / 100.0),
                            _updateCts.Token);
                        if (!toolsRes.Ok)
                        {
                            SetHomeStatus("DirectX 11 setup failed", toolsRes.Error, 0);
                            MessageBox.Show(this, $"DirectX 11 setup failed:\n\n{toolsRes.Error}", "DirectX 11 Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            return;
                        }

                        var runRes = await D3D11Converter.RunAsync(
                            _rootDir,
                            GetGameDir(),
                            (msg, pct) => SetHomeStatus("Converting for DirectX 11...", msg, pct / 100.0),
                            _updateCts.Token);
                        if (!runRes.Ok)
                        {
                            SetHomeStatus("DirectX 11 conversion failed", runRes.Error, 0);
                            MessageBox.Show(this, $"DirectX 11 conversion failed:\n\n{runRes.Error}", "DirectX 11 Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            return;
                        }

                        SetHomeStatus("DirectX 11 ready \u2014 launching...", "Launching game with -force-d3d11", 1.0);
                    }
                    finally
                    {
                        _isBusy = false;
                        UpdateActionState();
                    }
                }
                LaunchGame(_config.LaunchDebug, _config.LaunchDirectX11);
                break;
        }
    }

    private async Task RunLauncherUpdateAsync()
    {
        var launcher = _latestManifest?.Launcher;
        if (launcher == null || string.IsNullOrWhiteSpace(launcher.ExeUrl))
            return;

        _isBusy = true;
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        UpdateActionState();

        string tempExe = Path.Combine(Path.GetTempPath(), $"BlackBeaconLauncher_{launcher.Version}.exe");

        try
        {
            SetHomeStatus($"Updating launcher to v{launcher.Version}...", "Connecting to GitHub Releases...", 0);

            var progress = new Progress<DownloadProgress>(p =>
            {
                double frac = p.TotalBytes > 0 ? (double)p.BytesReceived / p.TotalBytes : 0;
                string totalStr = p.TotalBytes > 0 ? UpdateService.FormatBytes(p.TotalBytes) : "?";
                SetHomeStatus(
                    $"Downloading launcher v{launcher.Version}...",
                    $"{UpdateService.FormatBytes(p.BytesReceived)} / {totalStr}  \u00B7  {UpdateService.FormatBytes((long)p.BytesPerSecond)}/s",
                    frac);
            });

            await UpdateService.DownloadAndVerifyAsync(launcher.ExeUrl, launcher.ExeSha256, tempExe, progress, _updateCts.Token);
            SetHomeStatus("Restarting launcher...", "Applying update...", 1.0);
            UpdateService.LaunchSelfUpdateAndExit(tempExe);
        }
        catch (Exception ex)
        {
            _isBusy = false;
            _actionMode = PrimaryActionMode.UpdateLauncher;
            UpdateActionState();
            SetHomeStatus("Launcher update failed", ex.Message, 0);
            MessageBox.Show(this, $"Launcher update failed:\n\n{ex.Message}", "Update Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // Asks the updater program whether the game's files are behind the published release, and keeps the answer in _ceUpdate.
    // A kit without the updater, or a check that failed (offline), leaves no update pending: the player can still start the game they have.
    private async Task CheckCeUpdateAsync()
    {
        _ceUpdate = null;
        if (!CeUpdater.IsInstalled(_rootDir))
        {
            // An install made by the Cerulean Eternity installer before it carried the updater gets the program from the release, so it does not need a new install to be offered file updates.
            if (_latestManifest?.CeUpdater == null || !CeUpdater.LooksLikeCeInstall(_config)) return;
            SetHomeStatus("Installing the game file updater...", "Downloading the update program from the release", 0);
            if (!await CeUpdater.EnsureInstalledAsync(_rootDir, _latestManifest?.CeUpdater, _config)) return;
        }

        SetHomeStatus("Checking for game file updates...", "Reading the signed update list", 0);
        _ceUpdate = await CeUpdater.CheckAsync(_rootDir, GetGameDir());
    }

    // Brings the game's files up to date with the updater program, showing its progress, and then checks again so the button turns to PLAY.
    private async Task RunCeUpdateAsync()
    {
        if (UpdateService.IsGameRunning())
        {
            MessageBox.Show(this, "BBWinHost.exe is currently running. Please close the game before updating.", "Game Running", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            SetHomeStatus("Close BBWinHost.exe to update", "Waiting for game process to exit.", 0);
            return;
        }

        _isBusy = true;
        UpdateActionState();
        string error = await CeUpdater.ApplyAsync(
            _rootDir,
            GetGameDir(),
            (fraction, text) => SetHomeStatus($"Updating game files: {text}", "Downloading and rebuilding changed files", fraction * 0.95));
        _isBusy = false;

        if (error.Length > 0)
        {
            _actionMode = PrimaryActionMode.RetryUpdate;
            _primaryBtn.Text = "RETRY";
            _primaryBtn.Enabled = true;
            _secondaryPlayBtn.Enabled = false;
            _checkNowLink.Enabled = true;
            SetHomeStatus("Update failed \u2014 click RETRY", error, 0);
            MessageBox.Show(this, $"Game update failed:\n\n{error}", "Update Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        await CheckCeUpdateAsync();
        UpdateActionState();
        SetHomeStatus("Update complete \u2014 ready to launch", $"Launcher: v{_launcherVersion}", 1.0);
    }

    private async Task RunGameUpdateAsync(bool forceRepair)
    {
        if (_latestManifest?.Game == null || string.IsNullOrWhiteSpace(_latestManifest.Game.PatchUrl))
        {
            await CheckUpdatesAsync(allowAutoTrigger: false);
            if (_latestManifest?.Game == null || string.IsNullOrWhiteSpace(_latestManifest.Game.PatchUrl))
                return;
        }

        if (UpdateService.IsGameRunning())
        {
            MessageBox.Show(
                this,
                "BBWinHost.exe is currently running. Please close the game before updating.",
                "Game Running",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            SetHomeStatus("Close BBWinHost.exe to update", "Waiting for game process to exit.", 0);
            return;
        }

        var game = _latestManifest.Game;
        _isBusy = true;
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        UpdateActionState();

        string tempZip = Path.Combine(Path.GetTempPath(), $"BlackBeacon_Patch_{game.Version}.zip");

        try
        {
            string verb = forceRepair ? "Repairing" : "Updating";
            SetHomeStatus($"{verb} game to {game.Version}...", "Connecting to GitHub Releases...", 0);

            var progress = new Progress<DownloadProgress>(p =>
            {
                double frac = p.TotalBytes > 0 ? (double)p.BytesReceived / p.TotalBytes : 0;
                string totalStr = p.TotalBytes > 0 ? UpdateService.FormatBytes(p.TotalBytes) : "?";
                SetHomeStatus(
                    $"{verb} game ({game.Version})...",
                    $"{UpdateService.FormatBytes(p.BytesReceived)} / {totalStr}  \u00B7  {UpdateService.FormatBytes((long)p.BytesPerSecond)}/s",
                    frac * 0.85);
            });

            await UpdateService.DownloadAndVerifyAsync(game.PatchUrl, game.PatchSha256, tempZip, progress, _updateCts.Token);

            SetHomeStatus("Applying runtime patch...", "Verifying and updating managed files (StreamingAssets untouched).", 0.90);
            await UpdateService.ApplyGamePatchAsync(
                tempZip,
                GetGameDir(),
                _rootDir,
                game.Version,
                msg => SetHomeStatus(msg, "Preserving game data & settings...", 0.94),
                _updateCts.Token);

            _localState.GameVersion = game.Version;
            _config.InstalledGameVersion = game.Version;
            SaveConfig();

            _lastCheck = new UpdateCheckResult(
                Online: true,
                Manifest: _latestManifest,
                LauncherUpdateAvailable: false,
                GameUpdateAvailable: false,
                ErrorMessage: "");

            // The launcher's own patch does not touch the game's bundles, which the file updater tracks; look at those now so no update is skipped.
            await CheckCeUpdateAsync();
            _isBusy = false;
            RefreshVersionLabels();
            UpdateActionState();
            SetHomeStatus("Update complete — ready to launch", $"Game: {game.Version}  \u00B7  Launcher: v{_launcherVersion}", 1.0);
        }
        catch (Exception ex)
        {
            _isBusy = false;
            _actionMode = PrimaryActionMode.RetryUpdate;
            _primaryBtn.Text = "RETRY";
            _primaryBtn.Enabled = true;
            _secondaryPlayBtn.Enabled = IsGameInstalled();
            _checkNowLink.Enabled = true;
            SetHomeStatus("Update failed — click RETRY", ex.Message, 0);
            MessageBox.Show(this, $"Game update failed:\n\n{ex.Message}", "Update Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private (bool ok, string message) ValidateCdnFolder(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return (false, "Game Data / CDN folder not selected (required).");
        if (!Directory.Exists(dir))
            return (false, "Folder does not exist.");

        int abCount = 0;
        try
        {
            foreach (var _ in Directory.EnumerateFiles(dir, "*.ab", SearchOption.TopDirectoryOnly))
                abCount++;
        }
        catch (Exception ex)
        {
            return (false, $"Cannot read folder: {ex.Message}");
        }

        string[] requiredFiles = { "CriWare.acf", "bgm_main.acb", "6712a05740da999dbb9427c4fbb05d64.ab" };
        var missing = new List<string>();
        if (abCount == 0) missing.Add(".ab files (0 found)");
        foreach (string f in requiredFiles)
        {
            if (!File.Exists(Path.Combine(dir, f)))
                missing.Add(f);
        }

        if (missing.Count == 0)
            return (true, $"OK: Found {abCount} .ab files, CriWare.acf, bgm_main.acb, 6712a05740da999dbb9427c4fbb05d64.ab.");

        string msg = $"Missing: {string.Join(", ", missing)}";
        if (abCount == 0)
        {
            foreach (string subName in new[] { "assetbundles", "cdn", "data" })
            {
                string subPath = Path.Combine(dir, subName);
                if (!Directory.Exists(subPath)) continue;
                try
                {
                    bool hasAb = false;
                    foreach (var _ in Directory.EnumerateFiles(subPath, "*.ab", SearchOption.TopDirectoryOnly))
                    {
                        hasAb = true;
                        break;
                    }
                    if (hasAb)
                    {
                        msg += $" — try subfolder '{subName}\\'";
                        break;
                    }
                }
                catch { }
            }
        }
        return (false, msg);
    }

    private void UpdateCdnStatus()
    {
        var (ok, message) = ValidateCdnFolder(_cdnBox.Text.Trim());
        _cdnStatus.ForeColor = ok ? Theme.Ok : Theme.Warn;
        _cdnStatus.Text = message;
    }

    private void UpdateCriwareStatus()
    {
        string dir = _criBox.Text.Trim();
        if (string.IsNullOrEmpty(dir))
        {
            _criStatus.ForeColor = Theme.Warn;
            _criStatus.Text = "No CRIWARE folder selected (optional: audio & .usm video will be disabled).";
            return;
        }
        bool hasUnity = File.Exists(Path.Combine(dir, "cri_ware_unity.dll"));
        bool hasVpx = File.Exists(Path.Combine(dir, "cri_mana_vpx.dll"));
        if (hasUnity && hasVpx)
        {
            _criStatus.ForeColor = Theme.Ok;
            _criStatus.Text = "OK: Found cri_ware_unity.dll and cri_mana_vpx.dll.";
        }
        else
        {
            _criStatus.ForeColor = Theme.Warn;
            _criStatus.Text = $"Missing in folder: {(hasUnity ? "" : "cri_ware_unity.dll ")}{(hasVpx ? "" : "cri_mana_vpx.dll")}";
        }
    }

    private void SetInstalling(bool running)
    {
        _isInstalling = running;
        _apkBox.Enabled = !running;
        _cdnBox.Enabled = !running;
        _criBox.Enabled = !running;
        _outBox.Enabled = !running;
        foreach (var b in _browseBtns) b.Enabled = !running;
        _installBtn.Enabled = !running;
        _depsBtn.Enabled = !running;
        UpdateActionState();
    }

    private void AppendLog(string line)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(line));
            return;
        }
        _logBox.AppendText(line + Environment.NewLine);
        var m = Regex.Match(line, @"\[(\d+)/(\d+)\]");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int done) && int.TryParse(m.Groups[2].Value, out int total) && total > 0)
        {
            _setupProgress.Value = Math.Clamp(0.10 + (done * 0.75 / total), 0.10, 0.85);
        }
        else if (line.Contains("Running Il2CppDumper")) _setupProgress.Value = 0.05;
        else if (line.Contains("Injecting and patching")) _setupProgress.Value = 0.88;
        else if (line.Contains("Migrating Unity TagManager")) _setupProgress.Value = 0.95;
        else if (line.Contains("Installation complete!")) _setupProgress.Value = 1.0;
    }

    private static (int exitCode, string output) RunQuickCommand(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return (-1, "");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(4000);
            return (p.ExitCode, (stdout + "\n" + stderr).Trim());
        }
        catch
        {
            return (-1, "");
        }
    }

    private void CheckDependencies(bool showPopupAlways)
    {
        var lines = new StringBuilder();
        bool missingRequired = false;

        var (pyExe, pyPrefix) = ResolvePython();
        if (!string.IsNullOrEmpty(pyExe))
        {
            var (_, pyVer) = RunQuickCommand(pyExe, $"{pyPrefix}--version");
            lines.AppendLine($"[OK]   Python: {pyVer}");

            var (pkgRc, _) = RunQuickCommand(pyExe, $"{pyPrefix}-c \"import UnityPy, lz4, Crypto\"");
            lines.AppendLine(pkgRc == 0
                ? "[OK]   Python packages: UnityPy, lz4, pycryptodome"
                : "[INFO] Python packages: UnityPy / lz4 / pycryptodome will auto-install via pip during Install");
        }
        else
        {
            missingRequired = true;
            lines.AppendLine("[MISS] Python 3.10+ not found (install from https://www.python.org/downloads/)");
        }

        string winPatcherExe = Path.Combine(_rootDir, "tools", "WinPatcher", "WinPatcher.exe");
        bool isSelfContained = File.Exists(winPatcherExe) && new FileInfo(winPatcherExe).Length > 10 * 1024 * 1024;
        if (isSelfContained)
        {
            lines.AppendLine("[OK]   .NET 9 Runtime: Self-contained (bundled)");
        }
        else
        {
            var (dnRc, dnOut) = RunQuickCommand("dotnet", "--list-runtimes");
            if (dnRc == 0 && dnOut.Contains("Microsoft.NETCore.App 9."))
                lines.AppendLine("[OK]   .NET 9 Runtime: Installed");
            else
            {
                missingRequired = true;
                lines.AppendLine("[MISS] .NET 9 Runtime not found (install .NET 9 Desktop Runtime from https://dotnet.microsoft.com/download/dotnet/9.0)");
            }
        }

        bool hasWinPatcher = File.Exists(Path.Combine(_rootDir, "tools", "WinPatcher", "WinPatcher.exe"));
        bool hasCriPatcher = File.Exists(Path.Combine(_rootDir, "tools", "CriWarePatcher", "CriWarePatcher.exe"));
        if (hasWinPatcher && hasCriPatcher)
            lines.AppendLine("[OK]   Patchers: WinPatcher.exe & CriWarePatcher.exe");
        else
        {
            missingRequired = true;
            lines.AppendLine("[MISS] Patchers missing in tools\\ (WinPatcher.exe / CriWarePatcher.exe)");
        }

        bool hasDumper = File.Exists(Path.Combine(_rootDir, "tools", "Il2CppDumper", "Il2CppDumper.exe"));
        lines.AppendLine(hasDumper
            ? "[OK]   Il2CppDumper: Present in tools\\Il2CppDumper\\"
            : "[INFO] Il2CppDumper: Will auto-download from GitHub during Install");

        var (cdnOk, cdnMsg) = ValidateCdnFolder(_cdnBox.Text.Trim());
        if (cdnOk)
        {
            lines.AppendLine($"[OK]   Game Data / CDN: {cdnMsg}");
        }
        else
        {
            missingRequired = true;
            lines.AppendLine($"[MISS] Game Data / CDN: {cdnMsg}");
        }

        string report = lines.ToString().TrimEnd();
        _logBox.AppendText("=== Dependency Check ===" + Environment.NewLine + report + Environment.NewLine + Environment.NewLine);

        if (showPopupAlways)
        {
            string header = missingRequired
                ? "Some required dependencies are missing:\n\n"
                : "All required dependencies are installed!\n\n";
            MessageBox.Show(
                this,
                header + report,
                missingRequired ? "Missing Dependencies" : "Dependency Check",
                MessageBoxButtons.OK,
                missingRequired ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
    }

    private (string exe, string prefixArgs) ResolvePython()
    {
        string embedPy = Path.Combine(_rootDir, "python_embed", "python.exe");
        if (File.Exists(embedPy))
            return (embedPy, "");

        foreach (var cand in new[] { ("py", "-3 "), ("python", "") })
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo(cand.Item1, $"{cand.Item2}--version")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                p?.WaitForExit(3000);
                if (p?.ExitCode == 0) return cand;
            }
            catch { }
        }
        return ("", "");
    }

    private async Task RunInstallAsync()
    {
        string apk = _apkBox.Text.Trim();
        string cdn = _cdnBox.Text.Trim();
        string cri = _criBox.Text.Trim();
        string outDir = _outBox.Text.Trim();

        if (!File.Exists(apk))
        {
            MessageBox.Show(this, "Please select a valid patched .apk file.", "Missing APK", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var (cdnOk, cdnMsg) = ValidateCdnFolder(cdn);
        if (!cdnOk)
        {
            MessageBox.Show(this, $"Invalid Game Data / CDN folder:\n\n{cdnMsg}", "Invalid CDN Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(outDir))
        {
            MessageBox.Show(this, "Please select a target install directory.", "Missing Install Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var (pyExe, pyPrefix) = ResolvePython();
        if (string.IsNullOrEmpty(pyExe))
        {
            MessageBox.Show(this, "Python 3.10+ is required on PATH (or via 'py -3').", "Python Not Found", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        string installPy = Path.Combine(_rootDir, "scripts", "install.py");
        if (!File.Exists(installPy))
        {
            MessageBox.Show(this, $"Installer script not found:\n{installPy}", "Missing Script", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        SaveConfig();
        _logBox.Clear();
        _setupProgress.Value = 0.02;
        SetInstalling(true);

        bool hasCri = !string.IsNullOrEmpty(cri) &&
                      File.Exists(Path.Combine(cri, "cri_ware_unity.dll")) &&
                      File.Exists(Path.Combine(cri, "cri_mana_vpx.dll"));
        string args = $"{pyPrefix}\"{installPy}\" --apk \"{apk}\" --out \"{outDir}\"";
        if (!string.IsNullOrEmpty(cdn)) args += $" --cdn \"{cdn}\"";
        args += hasCri ? $" --criware \"{cri}\"" : " --skip-criware";

        AppendLog($"> {pyExe} {args}");

        int exitCode = await Task.Run(() =>
        {
            var psi = new ProcessStartInfo(pyExe, args)
            {
                WorkingDirectory = _rootDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) AppendLog(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendLog("[ERR] " + e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            proc.WaitForExit();
            return proc.ExitCode;
        });

        SetInstalling(false);
        if (exitCode == 0)
        {
            _setupProgress.Value = 1.0;
            AppendLog("[Launcher] Install finished successfully.");

            string ver = _latestManifest?.Game?.Version ?? _localState.GameVersion;
            if (!string.IsNullOrWhiteSpace(ver))
            {
                _localState.GameVersion = ver;
                _config.InstalledGameVersion = ver;
                UpdateService.WriteLocalVersionState(_rootDir, outDir, ver, _launcherVersion);
                SaveConfig();
            }

            RefreshVersionLabels();
            UpdateActionState();
            SetHomeStatus("Install complete — ready to launch", $"Game: {(_localState.GameVersion.Length > 0 ? _localState.GameVersion : "Installed")}", 1.0);
        }
        else
        {
            var (errCode, errTitle, errExplain) = DiagnoseInstallError(_logBox.Text, exitCode);
            AppendLog("");
            AppendLog($"[Launcher] Install FAILED ({errCode}: {errTitle})");
            AppendLog($"[Launcher] {errExplain}");
            MessageBox.Show(
                this,
                $"Install failed ({errCode}: {errTitle})\n\n{errExplain}\n\nTip: Click 'EXPORT LOG' to save the full log.",
                $"Install Failed - {errCode}",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private static (string code, string title, string explanation) DiagnoseInstallError(string log, int exitCode)
    {
        string low = (log ?? "").ToLowerInvariant();
        // install.py prints "ERROR: APK file not found: <path>". Matching only "not found" and "apk" also caught "Il2CppDumper.exe not found" next to the .apk path in the command line.
        if (low.Contains("apk file not found"))
            return ("ERR_NO_APK", "APK File Not Found", "The selected .apk file could not be opened. Verify the path exists and is readable.");
        if (low.Contains("2147516566") || (low.Contains("il2cppdumper") && low.Contains("dotnet")))
            return ("ERR_IL2CPP_DOTNET", "Il2CppDumper Runtime Error", "Il2CppDumper could not start due to a missing runtime. Delete tools\\Il2CppDumper\\ and re-run Install so the Windows .NET Framework release is downloaded.");
        // Only the messages install.py prints when the curl.exe retry has failed as well; the words "urlopen" and "github" also appear in the log of a download that failed in Python and then succeeded through curl.
        if (low.Contains("curl.exe could not download") || low.Contains("curl.exe is not available"))
            return ("ERR_IL2CPP_DOWNLOAD", "Il2CppDumper Download Failed", "Could not download Il2CppDumper from GitHub. Check your internet connection or manually extract Il2CppDumper.exe into tools\\Il2CppDumper\\.");
        if (low.Contains("did not produce dummydll") || (low.Contains("il2cppdumper") && low.Contains("error")))
            return ("ERR_IL2CPP_FAILED", "Il2CppDumper Failed", "Il2CppDumper failed to extract DummyDll from libil2cpp.so + global-metadata.dat. Confirm you selected the valid Black Beacon Global APK.");
        // A module of the installer's own scripts that Python cannot find is a packaging problem, not a missing pip package.
        var missingModule = System.Text.RegularExpressions.Regex.Match(low, "no module named '([^']+)'");
        if (missingModule.Success && missingModule.Groups[1].Value is not ("unitypy" or "lz4" or "crypto"))
            return ("ERR_INSTALLER_FILES", "Installer Script Missing", $"Python could not import '{missingModule.Groups[1].Value}', a file of the installer's scripts folder. Re-run the Setup exe so the scripts folder is restored, then retry.");
        if (low.Contains("modulenotfounderror") || low.Contains("pip"))
            return ("ERR_PIP_FAILED", "Python Dependency Install Failed", "A required Python package (UnityPy, lz4, or pycryptodome) failed to import or install. Run: py -3 -m pip install UnityPy lz4 pycryptodome");
        if (low.Contains("microsoft.netcore.app") || low.Contains("you must install .net") || low.Contains("-2147450730"))
            return ("ERR_DOTNET9_MISSING", ".NET 9 Runtime Missing", "WinPatcher / CriWarePatcher require .NET 9 Desktop Runtime (x64). Install it from https://dotnet.microsoft.com/download/dotnet/9.0 and retry.");
        if (low.Contains("winpatcher stderr") || low.Contains("criwarepatcher stderr"))
            return ("ERR_PATCHER_FAILED", "Managed Assembly Patcher Failed", "WinPatcher or CriWarePatcher failed while patching extracted DLLs. Check the log above for the exact assembly error.");
        if (low.Contains("failed to extract any hot-update dlls"))
            return ("ERR_HOTUPDATE_EXTRACT", "Hot-Update DLL Extraction Failed", "Could not find hot-update DLLs in the APK/CDN bundles. Ensure the APK is the patched Cerulean Eternity APK.");
        if (low.Contains("permissionerror") || low.Contains("access is denied") || low.Contains("being used by another process"))
            return ("ERR_ACCESS_DENIED", "File Locked / Permission Denied", "A target file is locked (is BBWinHost.exe still running?) or folder permissions are restricted. Close the game and retry.");
        if (low.Contains("no space left") || low.Contains("there is not enough space"))
            return ("ERR_DISK_FULL", "Insufficient Disk Space", "Repacking AssetBundles requires ~10 GB of free space on the target drive. Free up space or choose another Target Install Directory.");
        if (low.Contains("bulk_repack_win64") || low.Contains("failed="))
            return ("ERR_BUNDLE_REPACK", "AssetBundle Repack Failed", "One or more AssetBundles failed to decrypt/repack. Verify the APK and CDN folder are complete and not corrupted.");
        return ("ERR_UNKNOWN", $"Installer Exited With Code {exitCode}", "An unexpected error occurred during installation. Inspect the log box or click 'EXPORT LOG' for details.");
    }

    private void ExportLog()
    {
        try
        {
            string outDir = GetGameDir();
            using var dlg = new SaveFileDialog
            {
                Title = "Export Installer & Game Log",
                Filter = "Text Files (*.txt)|*.txt|Log Files (*.log)|*.log|All Files (*.*)|*.*",
                FileName = $"BlackBeacon_Log_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
                InitialDirectory = Directory.Exists(outDir) ? outDir : _rootDir
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;

            var sb = new StringBuilder();
            sb.AppendLine("=== BlackBeaconLauncher Log ===");
            sb.AppendLine($"Exported: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"Launcher: v{_launcherVersion}");
            sb.AppendLine($"Game Ver: {_localState.GameVersion}");
            sb.AppendLine($"APK: {_apkBox.Text.Trim()}");
            sb.AppendLine($"CDN: {_cdnBox.Text.Trim()}");
            sb.AppendLine($"CRIWARE: {_criBox.Text.Trim()}");
            sb.AppendLine($"Target: {outDir}");
            sb.AppendLine();
            sb.AppendLine(_logBox.Text);

            string playerLog = Path.Combine(outDir, "player.log");
            if (File.Exists(playerLog))
            {
                var allLines = File.ReadAllLines(playerLog);
                int skip = Math.Max(0, allLines.Length - 200);
                sb.AppendLine();
                sb.AppendLine($"=== Game player.log (last {allLines.Length - skip} of {allLines.Length} lines) ===");
                for (int i = skip; i < allLines.Length; i++)
                    sb.AppendLine(allLines[i]);
            }

            File.WriteAllText(dlg.FileName, sb.ToString());
            MessageBox.Show(this, $"Log exported to:\n{dlg.FileName}", "Export Log", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to export log:\n{ex.Message}", "Export Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void LaunchGame(bool debug, bool useDirectX11 = false)
    {
        SaveConfig();
        string outDir = GetGameDir();
        string exe = Path.Combine(outDir, "BBWinHost.exe");
        if (!File.Exists(exe))
        {
            SwitchTab(1);
            return;
        }

        UpdateService.EnsureGameScriptingAssemblies(outDir);
        string logPath = Path.Combine(outDir, "player.log");
        string renderer = useDirectX11 ? "-force-d3d11" : "-force-gles";
        string debugFlag = debug ? " -bb-debug" : "";
        string args = $"{renderer}{debugFlag} -logFile \"{logPath}\"";

        Process.Start(new ProcessStartInfo(exe, args)
        {
            WorkingDirectory = outDir,
            UseShellExecute = true
        });

        if (_config.CloseOnLaunch)
            Close();
    }

    private string GetLogsDir()
    {
        string localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low", "BBWin");
        if (Directory.Exists(localLow)) return localLow;
        return GetGameDir();
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private void LoadConfig()
    {
        _config = new LauncherConfig { OutPath = Path.Combine(_rootDir, "Game") };
        if (!File.Exists(_configPath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<LauncherConfig>(File.ReadAllText(_configPath));
            if (loaded != null)
            {
                if (string.IsNullOrWhiteSpace(loaded.OutPath))
                    loaded.OutPath = Path.Combine(_rootDir, "Game");
                _config = loaded;
            }
        }
        catch { }
    }

    private void BuildNewsView()
    {
        _newsView.Size = new Size(1080, 598);
        _newsView.Dock = DockStyle.Fill;
        _newsView.BackColor = Theme.BgBase;
        _newsView.Padding = new Padding(36, 24, 36, 24);

        var title = new Label
        {
            Text = "NEWS / RELEASE NOTES",
            Font = Theme.UI(15f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            Location = new Point(36, 22),
            AutoSize = true
        };

        _newsStatus.Text = "Open this tab to load latest releases from GitHub.";
        _newsStatus.Font = Theme.UI(8.75f);
        _newsStatus.ForeColor = Theme.TextSecondary;
        _newsStatus.Location = new Point(36, 52);
        _newsStatus.AutoSize = true;

        _btnNewsGitHub.Text = "VIEW ON GITHUB";
        _btnNewsGitHub.IsPrimary = false;
        _btnNewsGitHub.Font = Theme.UI(8.25f, FontStyle.Bold);
        _btnNewsGitHub.Size = new Size(138, 32);
        _btnNewsGitHub.Location = new Point(_newsView.ClientSize.Width - 174, 24);
        _btnNewsGitHub.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _btnNewsGitHub.Click += (_, _) => OpenUrl(NewsService.ReleasesPageUrl);

        _btnNewsRefresh.Text = "REFRESH";
        _btnNewsRefresh.IsPrimary = false;
        _btnNewsRefresh.Font = Theme.UI(8.25f, FontStyle.Bold);
        _btnNewsRefresh.Size = new Size(100, 32);
        _btnNewsRefresh.Location = new Point(_newsView.ClientSize.Width - 284, 24);
        _btnNewsRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _btnNewsRefresh.Click += async (_, _) => await LoadNewsAsync();

        _newsBox.ReadOnly = true;
        _newsBox.BorderStyle = BorderStyle.FixedSingle;
        _newsBox.BackColor = Theme.BgSurface;
        _newsBox.ForeColor = Theme.TextPrimary;
        _newsBox.Font = Theme.UI(9.5f);
        _newsBox.DetectUrls = true;
        _newsBox.Location = new Point(36, 84);
        _newsBox.Size = new Size(_newsView.ClientSize.Width - 72, _newsView.ClientSize.Height - 108);
        _newsBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _newsBox.LinkClicked += (_, e) => { if (!string.IsNullOrEmpty(e.LinkText)) OpenUrl(e.LinkText); };

        _newsView.Controls.Add(title);
        _newsView.Controls.Add(_newsStatus);
        _newsView.Controls.Add(_btnNewsRefresh);
        _newsView.Controls.Add(_btnNewsGitHub);
        _newsView.Controls.Add(_newsBox);
    }

    private async Task LoadNewsAsync()
    {
        if (_newsLoading) return;
        _newsLoading = true;
        _btnNewsRefresh.Enabled = false;
        _newsStatus.ForeColor = Theme.TextSecondary;
        _newsStatus.Text = "Loading release notes from GitHub...";

        var (items, error) = await NewsService.FetchReleasesAsync();
        _newsLoading = false;
        _newsLoadedOnce = true;
        _btnNewsRefresh.Enabled = true;

        if (!string.IsNullOrEmpty(error))
        {
            _newsStatus.ForeColor = Theme.Accent;
            _newsStatus.Text = error;
            if (_newsBox.TextLength == 0)
                _newsBox.Text = $"Unable to load release notes.\r\n\r\n{error}\r\n\r\nVisit {NewsService.ReleasesPageUrl}";
            return;
        }

        _newsBox.SuspendLayout();
        _newsBox.Clear();

        if (items.Count == 0)
        {
            _newsStatus.Text = "No published releases found.";
            _newsBox.Text = $"No releases found yet.\r\n{NewsService.ReleasesPageUrl}";
            _newsBox.ResumeLayout();
            return;
        }

        _newsStatus.ForeColor = Theme.TextSecondary;
        _newsStatus.Text = $"Loaded {items.Count} recent release(s) from {UpdateService.RepoSlug}.";

        for (int i = 0; i < items.Count; i++)
        {
            var r = items[i];
            string badge = r.Prerelease ? "  [PRE-RELEASE]" : "";
            string dateStr = r.PublishedAt.HasValue ? r.PublishedAt.Value.ToLocalTime().ToString("yyyy-MM-dd") : "Unknown date";

            _newsBox.SelectionStart = _newsBox.TextLength;
            _newsBox.SelectionLength = 0;
            _newsBox.SelectionFont = Theme.UI(11.5f, FontStyle.Bold);
            _newsBox.SelectionColor = Theme.Accent;
            _newsBox.AppendText($"{r.Name}{badge}\r\n");

            _newsBox.SelectionFont = Theme.UI(8.5f, FontStyle.Regular);
            _newsBox.SelectionColor = Theme.TextSecondary;
            _newsBox.AppendText($"Tag: {r.TagName}   |   Published: {dateStr}   |   {r.HtmlUrl}\r\n\r\n");

            _newsBox.SelectionFont = Theme.UI(9.5f, FontStyle.Regular);
            _newsBox.SelectionColor = Theme.TextPrimary;
            _newsBox.AppendText($"{r.BodyText}\r\n");

            if (i < items.Count - 1)
            {
                _newsBox.SelectionFont = Theme.UI(8.5f, FontStyle.Regular);
                _newsBox.SelectionColor = Theme.Border;
                _newsBox.AppendText("\r\n────────────────────────────────────────────────────────────────────────────────────────\r\n\r\n");
            }
        }

        _newsBox.SelectionStart = 0;
        _newsBox.ScrollToCaret();
        _newsBox.ResumeLayout();
    }

    private void ApplyConfigToControls()
    {
        _apkBox.Text = _config.ApkPath;
        _cdnBox.Text = _config.CdnPath;
        _criBox.Text = _config.CriwarePath;
        _outBox.Text = _config.OutPath;
        _chkAutoUpdate.Checked = _config.AutoUpdateGame;
        _chkCloseOnLaunch.Checked = _config.CloseOnLaunch;
        _syncingLaunchChecks = true;
        _chkDebugLaunch.Checked = _config.LaunchDebug;
        _chkHomeDebug.Checked = _config.LaunchDebug;
        _chkHomeDx11.Checked = _config.LaunchDirectX11;
        _syncingLaunchChecks = false;
    }

    private void SaveConfig()
    {
        try
        {
            _config.ApkPath = _apkBox.Text.Trim();
            _config.CdnPath = _cdnBox.Text.Trim();
            _config.CriwarePath = _criBox.Text.Trim();
            _config.OutPath = _outBox.Text.Trim();
            _config.AutoUpdateGame = _chkAutoUpdate.Checked;
            _config.CloseOnLaunch = _chkCloseOnLaunch.Checked;
            _config.LaunchDebug = _chkHomeDebug.Checked;
            _config.LaunchDirectX11 = _chkHomeDx11.Checked;
            File.WriteAllText(_configPath, JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
