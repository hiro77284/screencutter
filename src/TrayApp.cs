using System.Diagnostics;
using Microsoft.Win32;

namespace ScreenCutter;

/// <summary>タスクトレイに常駐し、ホットキーでキャプチャを開始するアプリ本体。</summary>
public sealed class TrayApp : ApplicationContext
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "ScreenCutter";
    private const int CaptureHotkeyId = 0x5C01;
    private const int RepeatHotkeyId = 0x5C02;

    private AppSettings _settings;
    private readonly NotifyIcon _tray;
    private readonly HotkeyWindow _hotkey;
    private readonly ToolStripMenuItem _captureItem;
    private readonly ToolStripMenuItem _repeatItem;
    private readonly ToolStripMenuItem _sizeMenu;
    private readonly Icon _icon;
    private bool _busy;
    private string? _lastSavedPath;
    private RepeatSession? _repeat;

    /// <summary>実行中のリピート撮影。範囲と回数は開始時に決めたものを最後まで使う。</summary>
    private sealed class RepeatSession
    {
        public required System.Windows.Forms.Timer Timer { get; init; }
        public required Rectangle Bounds { get; set; }
        public required IntPtr Window { get; init; }
        public required bool WholeWindow { get; init; }
        public required string Name { get; init; }
        public required int Total { get; init; }
        public required int IntervalMs { get; init; }
        public int Done { get; set; }
    }

    public TrayApp()
    {
        _settings = AppSettings.Load();
        _icon = LoadIcon();

        _captureItem = new ToolStripMenuItem("キャプチャ開始", null, (_, _) => StartCapture());
        _captureItem.Font = new Font(_captureItem.Font, FontStyle.Bold);
        _repeatItem = new ToolStripMenuItem("リピート撮影開始", null, (_, _) => ToggleRepeat());
        _sizeMenu = new ToolStripMenuItem("切り出しサイズ");

        var menu = new ContextMenuStrip();
        menu.Items.Add(_captureItem);
        menu.Items.Add(_repeatItem);
        menu.Items.Add(_sizeMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("保存先フォルダを開く", null, (_, _) => OpenSaveFolder());
        menu.Items.Add("設定...", null, (_, _) => ShowSettings());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了", null, (_, _) => ExitThread());

        _tray = new NotifyIcon
        {
            Icon = _icon,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowSettings();
        _tray.BalloonTipClicked += (_, _) => RevealLastSaved();

        _hotkey = new HotkeyWindow();
        _hotkey.Pressed += (_, id) =>
        {
            if (id == RepeatHotkeyId) ToggleRepeat();
            else StartCapture();
        };

        RefreshMenu();
        string? failed = RegisterHotkeys();
        if (failed != null)
        {
            _tray.ShowBalloonTip(5000, "ScreenCutter",
                $"ホットキー {failed} を登録できませんでした。他のアプリが使用している可能性があります。設定から変更してください。",
                ToolTipIcon.Warning);
        }
        else
        {
            _tray.ShowBalloonTip(2500, "ScreenCutter",
                $"タスクトレイに常駐しました。{HotkeyText()} でキャプチャを開始します。", ToolTipIcon.Info);
        }
    }

    private static Icon LoadIcon()
    {
        using Stream? s = typeof(TrayApp).Assembly.GetManifestResourceStream("ScreenCutter.app.ico");
        return s != null ? new Icon(s, SystemInformation.SmallIconSize) : (Icon)SystemIcons.Application.Clone();
    }

    private string HotkeyText() => HotkeyWindow.Describe(_settings.HotkeyModifiers, _settings.HotkeyKey);

    private string RepeatHotkeyText() => HotkeyWindow.Describe(_settings.RepeatHotkeyModifiers, _settings.RepeatHotkeyKey);

    /// <summary>両方のホットキーを登録し、登録できなかったキーの表示名を返す（すべて成功なら null）。</summary>
    private string? RegisterHotkeys()
    {
        var failed = new List<string>();
        if (!_hotkey.Register(CaptureHotkeyId, _settings.HotkeyModifiers, _settings.HotkeyKey))
            failed.Add(HotkeyText());
        if (!_hotkey.Register(RepeatHotkeyId, _settings.RepeatHotkeyModifiers, _settings.RepeatHotkeyKey))
            failed.Add(RepeatHotkeyText());
        return failed.Count == 0 ? null : string.Join(" / ", failed);
    }

    private void RefreshMenu()
    {
        _captureItem.Text = $"キャプチャ開始\t{HotkeyText()}";
        string repeatKey = _settings.RepeatHotkeyKey == Keys.None ? "" : $"\t{RepeatHotkeyText()}";
        _repeatItem.Text = _repeat != null
            ? $"リピート撮影を中止 ({_repeat.Done}/{_repeat.Total}){repeatKey}"
            : $"リピート撮影開始{repeatKey}";

        _sizeMenu.DropDownItems.Clear();
        for (int i = 0; i < _settings.Presets.Count; i++)
        {
            int index = i;
            var item = new ToolStripMenuItem(_settings.Presets[i].ToString())
            {
                Checked = i == _settings.ActivePresetIndex,
            };
            item.Click += (_, _) =>
            {
                _settings.ActivePresetIndex = index;
                SaveSettings();
                RefreshMenu();
            };
            _sizeMenu.DropDownItems.Add(item);
        }

        string tip = _repeat != null
            ? $"ScreenCutter - リピート撮影中 {_repeat.Done}/{_repeat.Total}"
            : $"ScreenCutter - {_settings.ActivePreset.Width}×{_settings.ActivePreset.Height} ({HotkeyText()})";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void StartCapture()
    {
        if (_busy) return;
        if (_repeat != null)
        {
            // オーバーレイが次の撮影に写り込まないよう、リピート撮影中は通常のキャプチャを受け付けない
            _tray.ShowBalloonTip(3000, "リピート撮影中です",
                $"中止するには {RepeatStopHint()}。", ToolTipIcon.Info);
            return;
        }
        _busy = true;
        try
        {
            Bitmap? captured;
            string name;
            using (CaptureOverlay overlay = RunOverlay(null))
            {
                captured = overlay.Result;
                name = overlay.ResultName;
            }

            if (captured != null)
            {
                using (captured)
                    SaveCapture(captured, name, _settings.ShowNotification);
            }
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(5000, "キャプチャに失敗しました", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>範囲選びの画面を出し、閉じたあとで変えたサイズ・保存形式・モードを設定に残す。</summary>
    private CaptureOverlay RunOverlay(string? repeatInfo)
    {
        var overlay = new CaptureOverlay(_settings.Presets, _settings.ActivePresetIndex, _settings.Format, _settings.Quality,
            _settings.LastMode, repeatInfo);
        overlay.ShowDialog();

        // キャプチャ中に変えたサイズ・保存形式・モードは、次回以降もそのまま使う
        if (overlay.PresetIndex != _settings.ActivePresetIndex || overlay.Format != _settings.Format
            || overlay.Quality != _settings.Quality || overlay.Mode != _settings.LastMode)
        {
            _settings.ActivePresetIndex = overlay.PresetIndex;
            _settings.Format = overlay.Format;
            _settings.Quality = overlay.Quality;
            _settings.LastMode = overlay.Mode;
            SaveSettings();
            RefreshMenu();
        }
        return overlay;
    }

    // ---- リピート撮影 ----

    private string RepeatStopHint() => _settings.RepeatHotkeyKey == Keys.None
        ? "トレイメニューの「リピート撮影を中止」を選んでください"
        : $"{RepeatHotkeyText()} を押すか、トレイメニューの「リピート撮影を中止」を選んでください";

    private static string Seconds(double s) => s.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " 秒";

    /// <summary>リピート撮影のホットキー / メニュー。撮影中なら中止、そうでなければ範囲を選ばせて開始する。</summary>
    private void ToggleRepeat()
    {
        if (_repeat != null)
        {
            StopRepeat(canceled: true);
            return;
        }
        if (_busy) return;
        _busy = true;
        try
        {
            int total = _settings.RepeatCount;
            double interval = _settings.RepeatIntervalSeconds;
            double delay = _settings.RepeatInitialDelaySeconds;
            string info = $"{total} 回 / {Seconds(interval)}間隔 / 1 枚目は {Seconds(delay)}後";

            Rectangle bounds;
            IntPtr window;
            bool wholeWindow;
            string name;
            using (CaptureOverlay overlay = RunOverlay(info))
            {
                if (overlay.DialogResult != DialogResult.OK || overlay.ResultBounds.IsEmpty) return;
                bounds = overlay.ResultBounds;
                window = overlay.ResultWindow;
                wholeWindow = overlay.Mode == CaptureMode.WindowFull;
                name = overlay.ResultName;
            }

            var timer = new System.Windows.Forms.Timer();
            _repeat = new RepeatSession
            {
                Timer = timer,
                Bounds = bounds,
                Window = window,
                WholeWindow = wholeWindow,
                Name = name,
                Total = total,
                IntervalMs = (int)Math.Round(interval * 1000),
            };
            timer.Tick += (_, _) => RepeatTick();
            // 0 秒でも、閉じたばかりのオーバーレイが写り込まないよう少しだけ待つ
            timer.Interval = Math.Max(200, (int)Math.Round(delay * 1000));
            timer.Start();
            RefreshMenu();

            if (_settings.ShowNotification)
            {
                _tray.ShowBalloonTip(3000, "リピート撮影を開始しました",
                    $"{info}。中止するには {RepeatStopHint()}。", ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            StopRepeat(canceled: true, quiet: true);
            _tray.ShowBalloonTip(5000, "リピート撮影を開始できませんでした", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private void RepeatTick()
    {
        if (_repeat is not RepeatSession r) return;
        r.Timer.Interval = Math.Max(100, r.IntervalMs);
        try
        {
            // ウィンドウを選んだ場合は、動かされても追いかける（閉じた・最小化したときは最後の位置のまま）
            if (r.Window != IntPtr.Zero && WindowFinder.Refresh(r.Window) is WindowInfo w)
            {
                Rectangle now = r.WholeWindow ? w.Bounds : w.Client;
                now.Intersect(SystemInformation.VirtualScreen);
                if (!now.IsEmpty) r.Bounds = now;
            }

            using (var bitmap = new Bitmap(r.Bounds.Width, r.Bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bitmap))
                    g.CopyFromScreen(r.Bounds.Location, Point.Empty, r.Bounds.Size, CopyPixelOperation.SourceCopy);
                // 1 枚ごとの通知は次の撮影に写り込むので出さない
                SaveCapture(bitmap, r.Name, notify: false);
            }
            r.Done++;
        }
        catch (Exception ex)
        {
            StopRepeat(canceled: true, quiet: true);
            _tray.ShowBalloonTip(5000, "リピート撮影を中断しました", $"{r.Done + 1} 枚目で失敗しました: {ex.Message}", ToolTipIcon.Error);
            return;
        }

        if (r.Done >= r.Total) StopRepeat(canceled: false);
        else RefreshMenu();
    }

    private void StopRepeat(bool canceled, bool quiet = false)
    {
        if (_repeat is not RepeatSession r) return;
        _repeat = null;
        r.Timer.Stop();
        r.Timer.Dispose();
        RefreshMenu();
        if (quiet) return;
        string title = canceled ? "リピート撮影を中止しました" : "リピート撮影が終わりました";
        _tray.ShowBalloonTip(3000, title, $"{r.Done} / {r.Total} 枚を {_settings.SaveFolder} に保存しました。", ToolTipIcon.Info);
    }

    private void SaveCapture(Bitmap bitmap, string presetName, bool notify)
    {
        DateTime now = DateTime.Now;
        string today = now.ToString("yyyy-MM-dd");
        if (_settings.ResetSequenceDaily && _settings.LastSequenceDate != today)
            _settings.NextSequence = 1;

        Directory.CreateDirectory(_settings.SaveFolder);
        string ext = ImageSaver.Extension(_settings.Format);
        bool usesSeq = FileNameBuilder.UsesSequence(_settings.FileNameTemplate);
        SizePreset preset = new(presetName, bitmap.Width, bitmap.Height);

        int seq = _settings.NextSequence;
        string path;
        while (true)
        {
            string baseName = FileNameBuilder.Build(_settings.FileNameTemplate, now, seq, preset);
            path = Path.Combine(_settings.SaveFolder, baseName + ext);
            if (!File.Exists(path)) break;
            if (usesSeq)
            {
                seq++;
                continue;
            }
            // 連番を使わないテンプレートで同名ファイルがある場合は (2), (3)... を付ける
            for (int n = 2; File.Exists(path); n++)
                path = Path.Combine(_settings.SaveFolder, $"{baseName} ({n}){ext}");
            break;
        }

        ImageSaver.Save(bitmap, path, _settings.Format, _settings.Quality);

        if (usesSeq)
        {
            _settings.NextSequence = seq + 1;
            _settings.LastSequenceDate = today;
            SaveSettings();
        }

        if (_settings.CopyToClipboard)
        {
            try { Clipboard.SetImage(bitmap); } catch { /* クリップボードが使用中でも保存自体は成功扱い */ }
        }

        _lastSavedPath = path;
        if (notify)
            _tray.ShowBalloonTip(2000, "保存しました", path, ToolTipIcon.Info);
    }

    private void SaveSettings()
    {
        try
        {
            _settings.Save();
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(5000, "設定を保存できませんでした", ex.Message, ToolTipIcon.Error);
        }
    }

    private SettingsForm? _settingsForm;

    private void ShowSettings()
    {
        if (_settingsForm != null)
        {
            _settingsForm.Activate();
            return;
        }

        _hotkey.UnregisterAll(); // 設定画面でホットキーを入力できるように一時解除
        try
        {
            using (_settingsForm = new SettingsForm(_settings.Clone(), IsStartupEnabled()))
            {
                if (_settingsForm.ShowDialog() == DialogResult.OK)
                {
                    _settings = _settingsForm.Settings;
                    SaveSettings();
                    SetStartupEnabled(_settingsForm.StartWithWindows);
                }
            }
        }
        finally
        {
            _settingsForm = null;
            RefreshMenu();
            if (RegisterHotkeys() is string failed)
            {
                MessageBox.Show($"ホットキー {failed} を登録できませんでした。\n他のアプリが使用している可能性があります。別のキーを設定してください。",
                    "ScreenCutter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    private void OpenSaveFolder()
    {
        try
        {
            Directory.CreateDirectory(_settings.SaveFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.SaveFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "ScreenCutter", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RevealLastSaved()
    {
        if (_lastSavedPath == null || !File.Exists(_lastSavedPath)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSavedPath}\"") { UseShellExecute = true });
    }

    private static bool IsStartupEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) != null;
    }

    private static void SetStartupEnabled(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enabled && Environment.ProcessPath != null)
            key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\"");
        else
            key.DeleteValue(RunValueName, false);
    }

    protected override void ExitThreadCore()
    {
        StopRepeat(canceled: true, quiet: true);
        _hotkey.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
