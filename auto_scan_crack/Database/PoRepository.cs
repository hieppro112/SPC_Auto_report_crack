using System.Data;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace auto_scan_crack.Database
{
    /// <summary>
    /// Truy vấn số lượng hàng tốt (GOODCNT) của PO trong MANUFASPCPD.
    /// Chuỗi kết nối đọc từ file connection.txt đặt cạnh file exe (không ghi trong code, không commit lên git).
    /// </summary>
    public static class PoRepository
    {
        public const string ConnectionFileName = "connection.txt";

        public static string ConnectionFilePath => Path.Combine(AppContext.BaseDirectory, ConnectionFileName);

        private const string GoodCountSql = """
            SELECT  SUM(ISNULL(mfpda.AMNT, 0) - ISNULL(mfpda.BADCNT, 0)) AS GOODCNT,
                    COUNT(*) AS ROWCNT
            FROM MANUFASPCPD.dbo.MANUFA_F_PD_DT_ASSIST AS mfpda
            WHERE mfpda.AUFNR = @po;
            """;

        /// <summary>
        /// GOODCNT = AMNT - BADCNT của PO (cộng dồn nếu PO có nhiều dòng).
        /// Trả về null nếu không có dòng nào cho PO này.
        /// </summary>
        public static async Task<int?> GetGoodCountAsync(string po, CancellationToken ct = default)
        {
            await using var conn = new SqlConnection(LoadConnectionString());
            await conn.OpenAsync(ct);

            await using var cmd = new SqlCommand(GoodCountSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.Add("@po", System.Data.SqlDbType.NVarChar, 50).Value = po;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.GetInt32(1) == 0)
                return null;
            return reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0));
        }

        // ===== Thời gian cho 1 sản phẩm: tên SP → kích thước D → perform_second =====

        /// <summary>Không tra được perform_second theo D thì dùng số giây này cho mỗi sản phẩm.</summary>
        public const double DefaultSecondsPerPiece = 7;

        // Tên sản phẩm của PO (ưu tiên RONAME, trống thì lấy PHTX)
        private const string ProductNameSql = """
            SELECT TOP 1
                CASE
                    WHEN DTL.RONAME IS NOT NULL AND LTRIM(RTRIM(DTL.RONAME)) <> ''
                        THEN DTL.RONAME
                    ELSE req.PHTX
                END AS ProductName
            FROM MANUFASPCPD.dbo.MANUFA_F_PD_DT_REQ_HED req
            LEFT JOIN MANUFASPCPD.dbo.MANUFA_F_PD_DT_ORDER_DTL DTL
                ON req.KDAUF = DTL.VBELN
            WHERE req.AUFNR = @po;
            """;

        // Thời gian chuẩn theo D (so gần đúng để tránh sai số số thực, vd 4.763)
        private const string PerformSecondSql = """
            SELECT TOP 1 perform_second
            FROM KVH.dbo.CrackTimmerMaster
            WHERE ABS(SizeD - @d) < 0.0005
            ORDER BY ABS(SizeD - @d);
            """;

        /// <summary>Kết quả tra thời gian/sản phẩm. IsDefault = true nghĩa là đang dùng 7 giây mặc định (Basis ghi lý do).</summary>
        public sealed record PieceTime(double SecondsPerPiece, string? ProductName, double? SizeD, bool IsDefault, string Basis);

        /// <summary>
        /// D = số ĐẦU TIÊN trong tên sản phẩm (hỗ trợ số thập phân: 4.763, 12.7...). Không có số → null.
        /// </summary>
        public static double? ParseSizeD(string? productName)
        {
            if (string.IsNullOrWhiteSpace(productName)) return null;
            var m = Regex.Match(productName, @"\d+(?:\.\d+)?");
            if (!m.Success) return null;
            // InvariantCulture: luôn hiểu "." là dấu thập phân, không phụ thuộc cài đặt vùng (vi-VN dùng ",")
            return double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        }

        /// <summary>
        /// Số giây cho 1 sản phẩm của PO: tên SP → D → perform_second (KVH.dbo.CrackTimmerMaster).
        /// Thiếu bước nào hoặc lỗi DB → dùng 7 giây mặc định. Không ném lỗi ra ngoài.
        /// </summary>
        public static async Task<PieceTime> GetSecondsPerPieceAsync(string po, CancellationToken ct = default)
        {
            string? productName = null;
            double? d = null;
            try
            {
                await using var conn = new SqlConnection(LoadConnectionString());
                await conn.OpenAsync(ct);

                await using (var cmd = new SqlCommand(ProductNameSql, conn) { CommandTimeout = 15 })
                {
                    cmd.Parameters.Add("@po", SqlDbType.NVarChar, 50).Value = po;
                    var r = await cmd.ExecuteScalarAsync(ct);
                    productName = r is null or DBNull ? null : r.ToString()?.Trim();
                }

                if (productName is null)
                    return Default(null, null, "không tìm thấy tên sản phẩm của PO");

                d = ParseSizeD(productName);
                if (d is null)
                    return Default(productName, null, "không tách được D từ tên sản phẩm");

                await using (var cmd = new SqlCommand(PerformSecondSql, conn) { CommandTimeout = 15 })
                {
                    cmd.Parameters.Add("@d", SqlDbType.Float).Value = d.Value;
                    var r = await cmd.ExecuteScalarAsync(ct);
                    if (r is null or DBNull)
                        return Default(productName, d, $"D={d.Value:0.###} không có trong CrackTimmerMaster");

                    var sec = Convert.ToDouble(r, CultureInfo.InvariantCulture);
                    if (sec <= 0)
                        return Default(productName, d, $"perform_second của D={d.Value:0.###} không hợp lệ ({sec})");

                    return new PieceTime(sec, productName, d, false, $"D={d.Value:0.###}");
                }
            }
            catch (Exception ex)
            {
                return Default(productName, d, "lỗi tra DB: " + ex.Message);
            }
        }

        private static PieceTime Default(string? productName, double? d, string reason) =>
            new(DefaultSecondsPerPiece, productName, d, true, $"mặc định {DefaultSecondsPerPiece:0}s ({reason})");

        internal static string LoadConnectionString()
        {
            var path = ConnectionFilePath;
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    $"Chưa có file cấu hình kết nối DB: {path}. Tạo file theo mẫu connection.example.txt.");

            // Bỏ các dòng trống và dòng ghi chú bắt đầu bằng #
            var cs = string.Join("", File.ReadAllLines(path)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#')));
            if (cs.Length == 0)
                throw new InvalidOperationException($"File {path} chưa có chuỗi kết nối.");
            return cs;
        }
    }
}
