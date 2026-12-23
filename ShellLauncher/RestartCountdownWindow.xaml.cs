using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace ShellLauncher
{
    public partial class RestartCountdownWindow : Window
    {
        private static readonly object Sync = new();
        private static DateOnly _shownDate;
        private static RestartCountdownWindow? _activeWindow;
        private readonly DateTime _restartAt;
        private readonly DispatcherTimer _timer;

        public RestartCountdownWindow()
        {
            InitializeComponent();
            _restartAt = DateTime.Today.AddMinutes(10);
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => RefreshCountdown();
            Closed += (_, _) =>
            {
                _timer.Stop();
                lock (Sync)
                {
                    if (ReferenceEquals(_activeWindow, this))
                        _activeWindow = null;
                }
                Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            };
            RefreshCountdown();
            _timer.Start();
        }

        public static void UpdateForConfig(string configPath, UpdateConfig config)
        {
            if (!config.ScheduledRestartEnabled || !config.ScheduledRestartPermissionGranted)
            {
                CancelCountdown();
                return;
            }

            DateTime now = DateTime.Now;
            DateTime restartAt = now.Date.AddMinutes(10);
            if (now < now.Date || now >= restartAt)
                return;

            lock (Sync)
            {
                DateOnly today = DateOnly.FromDateTime(now);
                if (_shownDate == today)
                    return;
                _shownDate = today;
            }

            var thread = new Thread(() =>
            {
                try
                {
                    var current = LauncherConfigStore.Load(configPath).UpdateSettings;
                    if (!current.ScheduledRestartEnabled || !current.ScheduledRestartPermissionGranted)
                        return;

                    var window = new RestartCountdownWindow();
                    lock (Sync)
                        _activeWindow = window;
                    window.Show();
                    Dispatcher.Run();
                }
                catch
                {
                    lock (Sync)
                        _activeWindow = null;
                }
            })
            {
                IsBackground = true,
                Name = "Scheduled restart countdown"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        public static void CancelCountdown()
        {
            RestartCountdownWindow? window;
            lock (Sync)
            {
                window = _activeWindow;
                _activeWindow = null;
                _shownDate = default;
            }

            if (window != null)
            {
                try { window.Dispatcher.BeginInvoke(window.Close); }
                catch { }
            }
        }

        private void RefreshCountdown()
        {
            TimeSpan remaining = _restartAt - DateTime.Now;
            if (remaining <= TimeSpan.Zero)
            {
                CountdownText.Text = "Restarting now";
                _timer.Stop();
                Close();
                return;
            }

            CountdownText.Text = $"{(int)remaining.TotalMinutes:00}:{remaining.Seconds:00}";
        }
    }
}
