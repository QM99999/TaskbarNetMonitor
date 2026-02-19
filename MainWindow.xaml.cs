using System;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;

// 别名定义，解决 WPF (Media) 和 WinForms (Forms) 的冲突
using WpfMedia = System.Windows.Media; 
using Forms = System.Windows.Forms; 
using Drawing = System.Drawing;

namespace TaskbarNetMonitor
{
    public class AppConfig
    {
        public double Left { get; set; } = 100;
        public double Top { get; set; } = 100;
        public bool IsLocked { get; set; } = false;
        public bool AutoStart { get; set; } = false;
        public bool AutoTrayAlign { get; set; } = true; 
    }

    public partial class MainWindow : Window
    {
        // --- Win32 API 导入 ---
        [DllImport("shell32.dll")]
        static extern int SHQueryUserNotificationState(out UserNotificationState state);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")]
        static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);
        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? className, string? windowTitle);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        public enum UserNotificationState {
            QUNS_NOT_PRESENT = 1, QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3,
            QUNS_PRESENTATION_MODE = 4, QUNS_ACCEPTS_NOTIFICATIONS = 5, QUNS_QUIET_TIME = 6, QUNS_APP = 7
        }

        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOMOVE = 0x0002; const uint SWP_NOSIZE = 0x0001; const uint SWP_NOACTIVATE = 0x0010;
        const int GWL_EXSTYLE = -20; const int WS_EX_TOOLWINDOW = 0x00000080;

        private NetworkInterface? _activeInterface;
        private long _lastReceived;
        private long _lastSent;
        private DispatcherTimer _timer;
        private string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
        private AppConfig _config = new();
        private Forms.NotifyIcon? _notifyIcon;

        public MainWindow()
        {
            InitializeComponent();
            LoadConfig();
            InitNetwork();
            UpdateSystemStyle();
            InitTrayIcon();
            
            // 同步菜单状态
            menuAutoAlign.IsChecked = _config.AutoTrayAlign;
            menuLock.IsChecked = _config.IsLocked;
            menuAutoStart.IsChecked = _config.AutoStart;

            SystemEvents.UserPreferenceChanged += (s, e) => UpdateSystemStyle();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) => {
                CheckFullScreenAndRender();
                if (_config.AutoTrayAlign) AlignToTray();
            };
            _timer.Start();

            this.MouseLeftButtonUp += Window_MouseLeftButtonUp;

            this.SourceInitialized += (s, e) => {
                this.Left = _config.Left;
                this.Top = _config.Top;
                var helper = new WindowInteropHelper(this);
                int exStyle = GetWindowLong(helper.Handle, GWL_EXSTYLE);
                SetWindowLong(helper.Handle, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
                EnsureTopmost();
            };
        }

        // 自动对齐托盘逻辑
        private void AlignToTray()
        {
            IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);
            if (hTaskbar == IntPtr.Zero) return;
            IntPtr hTray = FindWindowEx(hTaskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            if (hTray == IntPtr.Zero) return;

            if (GetWindowRect(hTray, out RECT trayRect))
            {
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null)
                {
                    double dpiX = source.CompositionTarget.TransformToDevice.M11;
                    // 紧贴托盘左侧
                    double targetLeft = (trayRect.Left / dpiX) - this.ActualWidth;
                    if (Math.Abs(this.Left - targetLeft) > 1)
                    {
                        this.Left = targetLeft;
                        // 垂直居中于任务栏
                        double screenHeight = SystemParameters.PrimaryScreenHeight;
                        double workAreaHeight = SystemParameters.WorkArea.Height;
                        if (SystemParameters.WorkArea.Top == 0 && screenHeight > workAreaHeight)
                        {
                            double taskbarHeight = screenHeight - workAreaHeight;
                            this.Top = workAreaHeight + (taskbarHeight - this.Height) / 2;
                        }
                    }
                }
            }
        }

        private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_config.AutoTrayAlign) { _config.Top = this.Top; _config.Left = this.Left; }
        }

        // XAML 菜单事件处理器
        private void ToggleAutoAlign_Click(object sender, RoutedEventArgs e)
        {
            _config.AutoTrayAlign = menuAutoAlign.IsChecked;
            SyncTrayMenu();
        }

        private void ToggleLock_Click(object sender, RoutedEventArgs e)
        {
            _config.IsLocked = menuLock.IsChecked;
            SyncTrayMenu();
        }

        private void ToggleAutoStart_Click(object sender, RoutedEventArgs e)
        {
            _config.AutoStart = menuAutoStart.IsChecked;
            SetAutoStart(_config.AutoStart);
            SyncTrayMenu();
        }

        private void SyncTrayMenu()
        {
            if (_notifyIcon?.ContextMenuStrip?.Items.Count >= 4)
            {
                if (_notifyIcon.ContextMenuStrip.Items[0] is Forms.ToolStripMenuItem item0)
                    item0.Checked = _config.AutoTrayAlign;
                if (_notifyIcon.ContextMenuStrip.Items[1] is Forms.ToolStripMenuItem item1)
                    item1.Checked = _config.IsLocked;
                if (_notifyIcon.ContextMenuStrip.Items[3] is Forms.ToolStripMenuItem item3)
                    item3.Checked = _config.AutoStart;
            }
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            if (_notifyIcon != null) 
            { 
                _notifyIcon.Visible = false; 
                _notifyIcon.Dispose();
            }
            System.Windows.Application.Current.Shutdown(); 
        }

        private void InitTrayIcon()
        {
            _notifyIcon = new Forms.NotifyIcon();
            _notifyIcon.Text = "TaskbarNetMonitor";
            _notifyIcon.Visible = true;
            using (var bitmap = new Drawing.Bitmap(16, 16))
            using (var g = Drawing.Graphics.FromImage(bitmap))
            {
                g.Clear(Drawing.Color.Transparent);
                g.FillRectangle(Drawing.Brushes.LimeGreen, 2, 8, 3, 6);
                g.FillRectangle(Drawing.Brushes.LimeGreen, 6, 4, 3, 10);
                g.FillRectangle(Drawing.Brushes.LimeGreen, 10, 6, 3, 8);
                _notifyIcon.Icon = Drawing.Icon.FromHandle(bitmap.GetHicon());
            }
            var contextMenu = new Forms.ContextMenuStrip();
            var itemAutoAlign = new Forms.ToolStripMenuItem("Follow Tray") { Checked = _config.AutoTrayAlign };
            itemAutoAlign.Click += (s, e) => { _config.AutoTrayAlign = !itemAutoAlign.Checked; menuAutoAlign.IsChecked = _config.AutoTrayAlign; SyncTrayMenu(); };
            var itemLock = new Forms.ToolStripMenuItem("Lock Position") { Checked = _config.IsLocked };
            itemLock.Click += (s, e) => { _config.IsLocked = !itemLock.Checked; menuLock.IsChecked = _config.IsLocked; SyncTrayMenu(); };
            var itemAutoStart = new Forms.ToolStripMenuItem("Run at Startup") { Checked = _config.AutoStart };
            itemAutoStart.Click += (s, e) => { _config.AutoStart = !itemAutoStart.Checked; menuAutoStart.IsChecked = _config.AutoStart; SetAutoStart(_config.AutoStart); SyncTrayMenu(); };
            var itemExit = new Forms.ToolStripMenuItem("Exit");
            itemExit.Click += (s, e) => { 
                if (_notifyIcon != null) { _notifyIcon.Visible = false; _notifyIcon.Dispose(); }
                System.Windows.Application.Current.Shutdown();
            };

            contextMenu.Items.Add(itemAutoAlign);
            contextMenu.Items.Add(itemLock);
            contextMenu.Items.Add(new Forms.ToolStripSeparator());
            contextMenu.Items.Add(itemAutoStart);
            contextMenu.Items.Add(itemExit);
            _notifyIcon.ContextMenuStrip = contextMenu;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private void SetAutoStart(bool enable)
        {
            try 
            {
                string? exePath = Environment.ProcessPath;
                using var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
                if (rk != null && exePath != null) 
                {
                    if (enable) 
                        rk.SetValue("TaskbarNetMonitor", exePath);
                    else if (rk.GetValue("TaskbarNetMonitor") != null) 
                        rk.DeleteValue("TaskbarNetMonitor");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SetAutoStart error: {ex.Message}");
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private void UpdateSystemStyle()
        {
            try {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                object? val = key?.GetValue("SystemUsesLightTheme");
                bool isLightTheme = (val is int i && i == 1);
                var brush = isLightTheme ? WpfMedia.Brushes.Black : WpfMedia.Brushes.White;
                txtUp.Foreground = brush;
                txtDown.Foreground = brush;
                double baseSize = System.Windows.SystemFonts.MessageFontSize;
                // 倍率设置为 1.15
                double targetSize = baseSize * 1.15; 
                txtUp.FontSize = targetSize;
                txtDown.FontSize = targetSize;
            } catch {
                txtUp.Foreground = WpfMedia.Brushes.White;
                txtDown.Foreground = WpfMedia.Brushes.White;
                txtUp.FontSize = 12; txtDown.FontSize = 12;
            }
        }

        private void CheckFullScreenAndRender()
        {
            UserNotificationState state;
            SHQueryUserNotificationState(out state);
            bool isGameOrPresentation = (state == UserNotificationState.QUNS_RUNNING_D3D_FULL_SCREEN || 
                                         state == UserNotificationState.QUNS_PRESENTATION_MODE || 
                                         state == UserNotificationState.QUNS_BUSY);
            if (isGameOrPresentation) { if (this.Visibility != Visibility.Collapsed) this.Visibility = Visibility.Collapsed; }
            else {
                if (this.Visibility != Visibility.Visible) { this.Visibility = Visibility.Visible; EnsureTopmost(); UpdateSystemStyle(); }
                UpdateSpeed();
                EnsureTopmost();
            }
        }

        private void EnsureTopmost()
        {
            try {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            } catch { }
        }

        private void InitNetwork()
        {
            _activeInterface = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(ni => ni.OperationalStatus == OperationalStatus.Up && !ni.Description.ToLower().Contains("virtual"));
            if (_activeInterface != null) {
                var stats = _activeInterface.GetIPStatistics();
                _lastReceived = stats.BytesReceived; _lastSent = stats.BytesSent;
            }
        }

        private void UpdateSpeed()
        {
            if (_activeInterface == null) { InitNetwork(); return; }
            try {
                var stats = _activeInterface.GetIPStatistics();
                txtDown.Text = $"↓: {FormatSize(stats.BytesReceived - _lastReceived)}";
                txtUp.Text = $"↑: {FormatSize(stats.BytesSent - _lastSent)}";
                _lastReceived = stats.BytesReceived; _lastSent = stats.BytesSent;
            } catch { _activeInterface = null; }
        }

        private string FormatSize(long bytes) => bytes < 1048576 ? $"{(bytes / 1024.0):F1} K/s" : $"{(bytes / 1048576.0):F1} M/s";
        private void Grid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { if (!_config.IsLocked && !_config.AutoTrayAlign) this.DragMove(); }
        private void LoadConfig() { if (File.Exists(configPath)) { try { _config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(configPath)) ?? new(); } catch { } } }
        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e) 
        { 
            try
            {
                _config.Left = this.Left; 
                _config.Top = this.Top; 
                File.WriteAllText(configPath, JsonSerializer.Serialize(_config));
                if (_notifyIcon != null) 
                { 
                    _notifyIcon.Visible = false; 
                    _notifyIcon.Dispose(); 
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Window_Closing error: {ex.Message}");
            }
        }
    }
}