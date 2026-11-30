using System.IO;

namespace auto_scan_crack
{
    /// <summary>
    /// Ghi lại mọi lỗi app báo (kèm giờ) vào %LocalAppData%\auto_scan_crack\error_log.txt
    /// để đọc lại khi thông báo lỗi tự đóng quá nhanh.
    /// File lớn hơn 1 MB thì đổi tên thành error_log.old.txt và bắt đầu file mới.
    /// </summary>
    internal static class ErrorLog
    {
        private const long MaxBytes = 1024 * 1024;

        public static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "error_log.txt");

        private static readonly object Gate = new();

        public static void Write(string title, string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    var info = new FileInfo(FilePath);
                    if (info.Exists && info.Length > MaxBytes)
                        File.Move(FilePath, Path.ChangeExtension(FilePath, ".old.txt"), overwrite: true);

                    var oneLine = message.Replace("\r", "").Replace("\n", " / ");
                    File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {title} | {oneLine}{Environment.NewLine}");
                }
            }
            catch
            {
                // ghi log lỗi thì bỏ qua, không làm hỏng luồng chính
            }
        }
    }
}
