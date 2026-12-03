using System.Configuration;
using System.Data;
using System.Windows;

namespace auto_scan_crack
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // Ghi log mọi lỗi chưa được bắt (để biết lý do nếu app bị tắt đột ngột)
            DispatcherUnhandledException += (_, args) =>
                AppLog.Write("LỖI CHƯA BẮT (UI) | " + args.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                AppLog.Write("LỖI CHƯA BẮT (AppDomain) | " + args.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                AppLog.Write("LỖI CHƯA BẮT (Task) | " + args.Exception);
                args.SetObserved();
            };

            base.OnStartup(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            AppLog.Write($"=== THOÁT APP (mã {e.ApplicationExitCode}) ===");
            base.OnExit(e);
        }
    }

}
