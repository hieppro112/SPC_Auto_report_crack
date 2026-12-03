using System.IO;
using System.Reflection;
using System.Text;

namespace auto_scan_crack
{
    /// <summary>
    /// Log toàn bộ hoạt động của app, mỗi ngày 1 file:
    /// %LocalAppData%\auto_scan_crack\log\yyyyMMdd.txt (tự xóa file cũ hơn 30 ngày).
    /// Không bao giờ ném lỗi ra ngoài.
    /// </summary>
    internal static class AppLog
    {
        public static readonly string LogDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "log");

        private static readonly object Gate = new();

        /// <summary>Phiên bản app (ClickOnce nếu có, không thì lấy từ assembly).</summary>
        public static string AppVersion =>
            Environment.GetEnvironmentVariable("ClickOnce_CurrentVersion")
            ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
            ?? "?";

        public static void Write(string message)
        {
            try
            {
                var now = DateTime.Now;
                var line = $"{now:HH:mm:ss.fff} | {message.Replace("\r", "").Replace("\n", " / ")}";
                lock (Gate)
                {
                    Directory.CreateDirectory(LogDir);
                    File.AppendAllText(Path.Combine(LogDir, $"{now:yyyyMMdd}.txt"), line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // ghi log lỗi thì bỏ qua, không làm hỏng luồng chính
            }
        }

        /// <summary>Xóa file log cũ hơn số ngày chỉ định.</summary>
        public static void CleanupOld(int keepDays = 30)
        {
            try
            {
                if (!Directory.Exists(LogDir)) return;
                foreach (var f in Directory.GetFiles(LogDir, "*.txt"))
                {
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-keepDays))
                        File.Delete(f);
                }
            }
            catch
            {
            }
        }
    }
}
