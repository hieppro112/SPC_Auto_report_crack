using System.Data;
using System.Globalization;
using System.IO;
using System.Net;
using auto_scan_crack.Database;
using Microsoft.Data.SqlClient;

namespace auto_scan_crack
{
    /// <summary>
    /// Kiểm tra thời lượng video camera → ghi KVH.dbo.CheckCrackPr (trước đây QAToolcheckCamera làm mỗi 3 phút).
    /// Chạy ở luồng nền mỗi khi quét PO:
    ///  1. Máy = F2_Camera_Master.process_name theo tên PC (giống QAToolcheckCamera / ToolAleart).
    ///  2. Lấy video .wmv sửa/tạo trong 24h ở ổ camera (Z:\ → E:\ → D:\), gom theo đúng mã PO.
    ///  3. Bỏ qua PO đã OK (isCrack = 0) và file vừa ghi trong 2 phút (camera còn đang quay).
    ///  4. Mỗi PO lấy video DÀI NHẤT; đọc lỗi / thời lượng 0 → không ghi, lần quét sau đọc lại.
    ///  5. Chuẩn = perform_second (theo D) × GOODCNT; thiếu dữ liệu → 30 giây.
    ///     Video đạt ≥ 50% chuẩn → isCrack = 0, ngắn hơn → 1 (đã 0 thì không lật lại 1).
    /// </summary>
    internal static class CrackChecker
    {
        private static readonly TimeSpan ScanWindow = TimeSpan.FromHours(24);
        private static readonly TimeSpan FileSettleTime = TimeSpan.FromMinutes(2);
        private const double FallbackThresholdSeconds = 30;

        /// <summary>Video chỉ cần đạt tỉ lệ này của thời gian chuẩn là OK (vd chuẩn 100s → quay ≥ 50s là đạt).</summary>
        private const double PassRatio = 0.5;
        private const string Tag = "[Crack]";

        private static int _running;   // 1 = đang có lượt kiểm tra

        private const string MachineSql = """
            SELECT TOP 1 process_name
            FROM F2Database.dbo.F2_Camera_Master
            WHERE pc_name = @pc
            ORDER BY reg_date DESC;
            """;

        private const string ConfirmedOkSql = """
            SELECT Po FROM KVH.dbo.CheckCrackPr
            WHERE CodeMachine = @machine
              AND isCrack = 0
              AND DateCreated >= DATEADD(HOUR, -48, GETDATE());
            """;

        // Trùng máy + PO → cập nhật; đã OK (0) thì không lật lại 1 và giữ nguyên Description / IdEmployee của lần OK
        private const string UpsertSql = """
            SET XACT_ABORT ON;
            BEGIN TRAN;
            UPDATE KVH.dbo.CheckCrackPr WITH (UPDLOCK, HOLDLOCK)
            SET isCrack     = CASE WHEN isCrack = 0 THEN 0 ELSE @isCrack END,
                Description = CASE WHEN isCrack = 0 THEN Description ELSE @description END,
                IdEmployee  = CASE WHEN isCrack = 0 THEN IdEmployee ELSE @idEmployee END,
                DateCreated = GETDATE()
            WHERE CodeMachine = @machine AND Po = @po;
            IF @@ROWCOUNT = 0
                INSERT INTO KVH.dbo.CheckCrackPr (CodeMachine, Po, isCrack, Description, IdEmployee)
                VALUES (@machine, @po, @isCrack, @description, @idEmployee);
            COMMIT;
            """;

        // ===== MSNV đã chạy từng PO (để ghi IdEmployee đúng người, kể cả khi kiểm tra lại PO cũ) =====

        private static readonly string PoEmployeeFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "po_msnv.json");
        private static readonly object EmployeeGate = new();
        private static Dictionary<string, PoEmployee>? _poEmployees;

        private sealed record PoEmployee(string Msnv, DateTime At);

        /// <summary>Ghi nhớ MSNV đã chạy PO (lưu ra file, giữ 3 ngày).</summary>
        public static void RememberEmployee(string po, string? msnv)
        {
            if (string.IsNullOrWhiteSpace(msnv)) return;
            lock (EmployeeGate)
            {
                var map = LoadEmployees();
                map[po] = new PoEmployee(msnv.Trim(), DateTime.Now);
                foreach (var old in map.Where(kv => DateTime.Now - kv.Value.At > TimeSpan.FromDays(3)).Select(kv => kv.Key).ToList())
                    map.Remove(old);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(PoEmployeeFile)!);
                    File.WriteAllText(PoEmployeeFile, System.Text.Json.JsonSerializer.Serialize(map));
                }
                catch (Exception ex)
                {
                    AppLog.Write($"{Tag} Không lưu được MSNV theo PO: {ex.Message}");
                }
            }
        }

        private static string? GetEmployee(string po)
        {
            lock (EmployeeGate)
                return LoadEmployees().TryGetValue(po, out var e) ? e.Msnv : null;
        }

        private static Dictionary<string, PoEmployee> LoadEmployees()
        {
            if (_poEmployees is not null) return _poEmployees;
            try
            {
                if (File.Exists(PoEmployeeFile))
                    _poEmployees = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, PoEmployee>>(File.ReadAllText(PoEmployeeFile));
            }
            catch
            {
                // file hỏng → bắt đầu lại
            }
            _poEmployees ??= new Dictionary<string, PoEmployee>(StringComparer.OrdinalIgnoreCase);
            if (_poEmployees.Comparer != StringComparer.OrdinalIgnoreCase)
                _poEmployees = new Dictionary<string, PoEmployee>(_poEmployees, StringComparer.OrdinalIgnoreCase);
            return _poEmployees;
        }

        /// <summary>
        /// Chạy 1 lượt kiểm tra ở luồng nền (không chặn giao diện). Lượt trước chưa xong thì bỏ qua.
        /// <paramref name="currentMsnv"/>: MSNV đang dùng — chỉ dùng cho PO chưa ghi nhớ được người chạy.
        /// </summary>
        public static void RunInBackground(string reason, string? currentMsnv = null)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                AppLog.Write($"{Tag} Lượt kiểm tra trước chưa xong → bỏ qua ({reason})");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(reason, currentMsnv);
                }
                catch (Exception ex)
                {
                    AppLog.Write($"{Tag} LỖI ({reason}) | {ex}");
                }
                finally
                {
                    Interlocked.Exchange(ref _running, 0);
                }
            });
        }

        private static async Task RunAsync(string reason, string? currentMsnv)
        {
            var started = DateTime.Now;
            var pcName = Dns.GetHostName().ToUpperInvariant();

            var folder = FindVideoFolder();
            if (folder is null)
            {
                AppLog.Write($"{Tag} ({reason}) PC {pcName}: không thấy ổ Z/E/D → bỏ qua");
                return;
            }

            await using var conn = new SqlConnection(PoRepository.LoadConnectionString());
            await conn.OpenAsync();

            var machine = await GetMachineAsync(conn, pcName);
            if (machine is null)
            {
                AppLog.Write($"{Tag} ({reason}) PC {pcName} chưa có trong F2_Camera_Master → bỏ qua");
                return;
            }

            var confirmedOk = await GetConfirmedOkPOsAsync(conn, machine);

            var now = DateTime.Now;
            var groups = new DirectoryInfo(folder)
                .EnumerateFiles("*.wmv")
                .Where(f => now - f.LastWriteTime <= ScanWindow || now - f.CreationTime <= ScanWindow)
                .GroupBy(f => GetPOFromFileName(Path.GetFileNameWithoutExtension(f.Name)) ?? "", StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Key.Length > 0)
                .ToList();
            var pending = groups.Where(g => !confirmedOk.Contains(g.Key)).ToList();

            AppLog.Write($"{Tag} --- Kiểm tra ({reason}) | PC {pcName} | máy {machine} | thư mục {folder}" +
                         $" | {groups.Count} PO có video trong 24h | {groups.Count - pending.Count} PO đã OK (bỏ qua)" +
                         $" | cần kiểm tra: {(pending.Count == 0 ? "(không)" : string.Join(", ", pending.Select(g => g.Key)))}");

            foreach (var g in pending)
                await CheckPoAsync(conn, machine, g.Key, g.ToList(), now, currentMsnv);

            AppLog.Write($"{Tag} Kiểm tra xong | {(DateTime.Now - started).TotalSeconds:0.0}s");
        }

        /// <summary>Đọc các video của 1 PO, lấy thời lượng dài nhất, so với ngưỡng rồi ghi CheckCrackPr.</summary>
        private static async Task CheckPoAsync(SqlConnection conn, string machine, string po, List<FileInfo> files, DateTime now, string? currentMsnv)
        {
            double longest = -1;
            foreach (var f in files)
            {
                if (now - f.LastWriteTime < FileSettleTime)
                {
                    AppLog.Write($"{Tag} PO {po} | {f.Name} | sửa lúc {f.LastWriteTime:HH:mm:ss} | đang ghi → bỏ qua");
                    continue;
                }

                var sec = GetVideoSeconds(f.FullName, out var error);
                AppLog.Write($"{Tag} PO {po} | {f.Name} | {f.Length / 1048576.0:0.0}MB | sửa lúc {f.LastWriteTime:dd/MM HH:mm:ss}" +
                             $" | thời lượng {sec:0.0}s" + (error is null ? "" : $" | LỖI: {error}"));
                if (sec > longest) longest = sec;
            }

            // Không đọc được thời lượng hợp lệ (-1 lỗi / 0 header chưa có) → KHÔNG ghi, lần sau đọc lại
            if (longest <= 0)
            {
                AppLog.Write($"{Tag} PO {po} | chưa đọc được thời lượng hợp lệ → không ghi");
                return;
            }

            // Ngưỡng = perform_second (theo D) × GOODCNT; thiếu dữ liệu → 30 giây
            int? good = null;
            try
            {
                good = await PoRepository.GetGoodCountAsync(po);
            }
            catch (Exception ex)
            {
                AppLog.Write($"{Tag} PO {po} | lỗi lấy GOODCNT: {ex.Message}");
            }
            var piece = await PoRepository.GetSecondsPerPieceAsync(po);

            bool useFallback = piece.IsDefault || good is null || good <= 0;
            double threshold = useFallback ? FallbackThresholdSeconds : piece.SecondsPerPiece * good!.Value;
            // Chỉ cần đạt 50% thời gian chuẩn (master) là OK
            double required = threshold * PassRatio;
            bool isCrack = longest < required;

            // Mô tả lưu vào cột Description: thời lượng thực tế so với thời gian chuẩn phải đạt
            var inv = CultureInfo.InvariantCulture;
            string description =
                $"Thực tế {longest.ToString("0.0", inv)}s ({(longest / threshold).ToString("P0", inv)})" +
                $" / Chuẩn {threshold.ToString("0.0", inv)}s" +
                (useFallback
                    ? " (mặc định 30s - thiếu dữ liệu D/GOODCNT)"
                    : $" ({good} × {piece.SecondsPerPiece.ToString("0.####", inv)}s, D={piece.SizeD?.ToString("0.###", inv)})") +
                $", cần ≥ {PassRatio.ToString("P0", inv)} = {required.ToString("0.0", inv)}s" +
                $" → {(isCrack ? $"THIẾU {(required - longest).ToString("0.0", inv)}s" : "ĐẠT")}";

            // MSNV: người đã chạy PO (ghi nhớ lúc chạy); không có thì dùng MSNV đang dùng trên app
            var runMsnv = GetEmployee(po);
            bool employeeFromRun = runMsnv is not null;
            string? idEmployee = runMsnv ?? (string.IsNullOrWhiteSpace(currentMsnv) ? null : currentMsnv.Trim());

            bool ok;
            try
            {
                await using var cmd = new SqlCommand(UpsertSql, conn) { CommandTimeout = 15 };
                cmd.Parameters.Add("@machine", SqlDbType.VarChar, 100).Value = machine;
                cmd.Parameters.Add("@po", SqlDbType.VarChar, 100).Value = po;
                cmd.Parameters.Add("@isCrack", SqlDbType.Bit).Value = isCrack;
                cmd.Parameters.Add("@description", SqlDbType.NVarChar, 500).Value = description;
                cmd.Parameters.Add("@idEmployee", SqlDbType.NVarChar, 20).Value = (object?)idEmployee ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync();
                ok = true;
            }
            catch (Exception ex)
            {
                AppLog.Write($"{Tag} PO {po} | LỖI ghi CheckCrackPr: {ex.Message}");
                ok = false;
            }

            AppLog.Write($"{Tag} PO {po} | SP=\"{piece.ProductName ?? "(không có)"}\"" +
                         $" | D={(piece.SizeD is { } d ? d.ToString("0.###", CultureInfo.InvariantCulture) : "?")}" +
                         $" | perform={(piece.IsDefault ? "?" : piece.SecondsPerPiece.ToString("0.####", CultureInfo.InvariantCulture) + "s")}" +
                         $" | GOODCNT={(good?.ToString() ?? "?")}" +
                         $" | ngưỡng {threshold:0.0}s" + (useFallback ? " (MẶC ĐỊNH - thiếu dữ liệu)" : "") +
                         $" | video dài nhất {longest:0.0}s → isCrack = {(isCrack ? 1 : 0)}" +
                         $" | Description \"{description}\"" +
                         $" | IdEmployee {idEmployee ?? "(trống)"}{(employeeFromRun ? "" : " (MSNV hiện tại)")}" +
                         (ok ? " | đã ghi" : " | GHI LỖI"));
        }

        /// <summary>Ổ chứa video camera: ưu tiên Z:\ → E:\ → D:\ (cùng thứ tự QAToolcheckCamera đang chọn).</summary>
        private static string? FindVideoFolder()
        {
            foreach (var root in new[] { @"Z:\", @"E:\", @"D:\" })
            {
                try
                {
                    if (Directory.Exists(root)) return root;
                }
                catch
                {
                    // ổ mạng lỗi → thử ổ tiếp theo
                }
            }
            return null;
        }

        private static async Task<string?> GetMachineAsync(SqlConnection conn, string pcName)
        {
            await using var cmd = new SqlCommand(MachineSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.Add("@pc", SqlDbType.VarChar, 100).Value = pcName;
            var r = await cmd.ExecuteScalarAsync();
            var s = r is null or DBNull ? null : r.ToString()?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }

        private static async Task<HashSet<string>> GetConfirmedOkPOsAsync(SqlConnection conn, string machine)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = new SqlCommand(ConfirmedOkSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.Add("@machine", SqlDbType.VarChar, 100).Value = machine;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (!reader.IsDBNull(0))
                    result.Add(reader.GetValue(0).ToString()!.Trim());
            }
            return result;
        }

        /// <summary>Mã PO từ tên file (không đuôi): phần trước dấu "-"; dài hơn 12 và kết thúc "000" → lấy 12 ký tự đầu.</summary>
        private static string? GetPOFromFileName(string nameWithoutExt)
        {
            var po = nameWithoutExt.Split('-')[0].Trim();
            if (po.Length == 0) return null;
            if (po.Length > 12 && po.EndsWith("000", StringComparison.Ordinal))
                return po[..12];
            return po;
        }

        /// <summary>Thời lượng video (giây). Lỗi → -1 và trả lý do qua error.</summary>
        private static double GetVideoSeconds(string path, out string? error)
        {
            error = null;
            try
            {
                using var f = TagLib.File.Create(path);
                return f.Properties.Duration.TotalSeconds;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return -1;
            }
        }
    }
}
