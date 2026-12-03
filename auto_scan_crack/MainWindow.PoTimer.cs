using System.Globalization;
using System.IO;
using System.Media;
using System.Text.Json;
using System.Windows.Threading;
using auto_scan_crack.Database;

namespace auto_scan_crack
{
    /// <summary>
    /// Đếm giờ cho PO: thời gian = GOODCNT × (giây/sản phẩm) × 115% (+15% thời gian chờ) + 10 giây bù.
    /// - GOODCNT = AMNT − BADCNT (MANUFA_F_PD_DT_ASSIST).
    /// - Giây/sản phẩm = perform_second theo kích thước D (tên SP → D → KVH.dbo.CrackTimmerMaster);
    ///   không tra được thì dùng 7 giây.
    /// Hết giờ → cửa sổ nhỏ góc phải (CHƯA XONG / KẾT THÚC), không che màn hình.
    /// Nút POFinish trên web vẫn khóa sau khi hết giờ, chỉ mở khi người dùng bấm KẾT THÚC.
    /// Trạng thái được lưu ra file để tắt/mở lại app vẫn tiếp tục đếm (và vẫn khóa nếu chưa KẾT THÚC).
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>Thời gian bù thêm cho mỗi PO (giây).</summary>
        private const int ExtraSeconds = 10;

        /// <summary>Cộng thêm thời gian chờ cho mỗi PO: 15% của (GOODCNT × giây/sản phẩm).</summary>
        private const double WaitExtraRatio = 0.15;

        /// <summary>Tra GOODCNT không thấy thì thử lại: mỗi 2 giây, tối đa 30 giây.</summary>
        private static readonly TimeSpan GoodCountRetryInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan GoodCountWaitTimeout = TimeSpan.FromSeconds(30);

        private static readonly string PoTimerFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "po_timer.json");

        /// <param name="SecondsPerPiece">Giây/sản phẩm đã dùng để tính (file cũ không có → 0, coi như 7 giây).</param>
        /// <param name="Basis">Nguồn của giây/sản phẩm, vd "D=10" hoặc "mặc định 7s (...)".</param>
        /// <param name="ExtraRatio">Tỉ lệ thời gian chờ cộng thêm đã dùng (file cũ không có → 0).</param>
        private sealed record PoTimerState(string Po, int GoodCount, DateTime StartedAt, DateTime EndAt,
                                           double SecondsPerPiece = PoRepository.DefaultSecondsPerPiece,
                                           string? Basis = null,
                                           double ExtraRatio = 0)
        {
            public double Sps => SecondsPerPiece > 0 ? SecondsPerPiece : PoRepository.DefaultSecondsPerPiece;

            /// <summary>Phần cộng thêm hiển thị, vd " + 15%" (không có thì rỗng).</summary>
            public string ExtraText => ExtraRatio > 0 ? $" + {ExtraRatio.ToString("P0", CultureInfo.InvariantCulture)}" : "";

            /// <summary>Công thức hiển thị, vd "50 × 5.2672s (D=10) + 15% + 10s".</summary>
            public string Formula =>
                $"{GoodCount} × {Sps.ToString("0.####", CultureInfo.InvariantCulture)}s" +
                (Basis is null ? "" : $" ({Basis})") + ExtraText + $" + {ExtraSeconds}s";
        }

        private readonly DispatcherTimer _poTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private PoTimerState? _poTimerState;

        /// <summary>Gọi 1 lần khi mở app: khôi phục PO đang đếm dở (nếu có).</summary>
        private void InitPoTimer()
        {
            _poTimer.Tick += (_, _) => PoTimerTick();
            try
            {
                if (File.Exists(PoTimerFile))
                    _poTimerState = JsonSerializer.Deserialize<PoTimerState>(File.ReadAllText(PoTimerFile));
            }
            catch
            {
                _poTimerState = null;   // file hỏng → bỏ qua
            }

            if (_poTimerState is not null)
            {
                AppLog.Write($"Khôi phục đếm giờ PO {_poTimerState.Po} | {_poTimerState.Formula}" +
                             $" | bắt đầu {_poTimerState.StartedAt:dd/MM HH:mm:ss} | đủ giờ lúc {_poTimerState.EndAt:dd/MM HH:mm:ss}");
                lblCurrentPO.Text = _poTimerState.Po;
                _poTimer.Start();
                PoTimerTick();   // nếu đã hết giờ trong lúc tắt app thì nhắc ngay
            }
        }

        /// <summary>
        /// Nhập PO vào WorkSupportSystem xong → lấy GOODCNT từ DB và bắt đầu đếm giờ (thay PO đang đếm trước đó).
        /// </summary>
        private async Task StartPoTimerAsync(string po, DateTime startedAt)
        {
            // Dữ liệu PO có thể chỉ được ghi vào DB sau khi WorkSupportSystem xử lý xong (chậm vài giây)
            // → chưa thấy (hoặc GOODCNT = 0) thì tra lại mỗi 2 giây, tối đa 30 giây rồi mới báo lỗi.
            int? good = null;
            var deadline = DateTime.Now + GoodCountWaitTimeout;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    good = await PoRepository.GetGoodCountAsync(po);
                }
                catch (Exception ex)
                {
                    ShowError("KHÔNG LẤY ĐƯỢC GOODCNT", $"PO: {po}\nKhông tính được thời gian cho PO.\n{ex.Message}");
                    return;
                }

                if (good > 0 || DateTime.Now + GoodCountRetryInterval > deadline) break;

                SetStatus($"PO: {po} | Chưa thấy GOODCNT trong DB — thử lại lần {attempt + 1} sau {GoodCountRetryInterval.TotalSeconds:0} giây...");
                await Task.Delay(GoodCountRetryInterval);
            }

            if (good is null)
            {
                ShowError("KHÔNG TÌM THẤY PO TRONG DB",
                    $"Sau {GoodCountWaitTimeout.TotalSeconds:0} giây PO {po} vẫn chưa có trong MANUFA_F_PD_DT_ASSIST " +
                    "nên không tính được thời gian.");
                return;
            }
            if (good <= 0)
            {
                ShowError("GOODCNT = 0",
                    $"Sau {GoodCountWaitTimeout.TotalSeconds:0} giây PO {po} vẫn có GOODCNT = {good} nên không đặt thời gian nhắc.");
                return;
            }

            // Giây/sản phẩm theo kích thước D (không tra được → 7 giây)
            SetStatus($"PO: {po} | GOODCNT = {good} — đang tra thời gian/sản phẩm theo kích thước D...");
            var piece = await PoRepository.GetSecondsPerPieceAsync(po);
            AppLog.Write($"PO {po} | SP=\"{piece.ProductName ?? "(không có)"}\"" +
                         $" | D={(piece.SizeD is { } d ? d.ToString("0.###", CultureInfo.InvariantCulture) : "?")}" +
                         $" | giây/SP = {piece.SecondsPerPiece.ToString("0.####", CultureInfo.InvariantCulture)}" +
                         (piece.IsDefault ? $" | {piece.Basis}" : " | theo CrackTimmerMaster"));

            // Thời gian = GOODCNT × giây/SP × (1 + 15%) + 10s
            var state = new PoTimerState(po, good.Value, startedAt,
                startedAt.AddSeconds(good.Value * piece.SecondsPerPiece * (1 + WaitExtraRatio) + ExtraSeconds),
                piece.SecondsPerPiece, piece.Basis, WaitExtraRatio);
            // PO cũ chưa KẾT THÚC mà bị thay bởi PO này → ghi lại PO cũ bị bỏ ở trạng thái nào
            if (_poTimerState is { } prev)
            {
                var rem = prev.EndAt - DateTime.Now;
                AppLog.Write($"{EarlySwitchTag} ĐÃ THAY đếm giờ: PO cũ {prev.Po} bị bỏ " +
                             (rem > TimeSpan.Zero
                                 ? $"khi CHƯA ĐỦ GIỜ (còn thiếu {FormatDuration(rem)}, đủ giờ lúc {prev.EndAt:HH:mm:ss})"
                                 : $"khi đã đủ giờ nhưng CHƯA bấm KẾT THÚC (quá {FormatDuration(-rem)})") +
                             $" → bắt đầu đếm PO {po}");
            }

            AppLog.Write($"Bắt đầu đếm giờ PO {po} | {state.Formula} = {FormatDuration(state.EndAt - state.StartedAt)}" +
                         $" | bắt đầu {state.StartedAt:HH:mm:ss} | đủ giờ lúc {state.EndAt:HH:mm:ss}");
            ClosePoFinishPrompt();   // PO mới thay PO cũ → bỏ cửa sổ nhắc của PO cũ
            _poTimerState = state;
            SavePoTimer(state);
            UpdatePoFinishLock();   // chưa đủ giờ → khóa nút POFinish trên web
            _poTimer.Start();
            PoTimerTick();
        }

        // ===== Đổi PO khi PO cũ chưa xong (chưa đủ giờ, hoặc đủ giờ nhưng chưa bấm KẾT THÚC) =====

        private const string EarlySwitchTag = "[ĐỔI PO SỚM]";

        /// <summary>
        /// Gọi ngay khi quét được PO: nếu PO cũ còn đang đếm giờ (chưa bấm KẾT THÚC) thì ghi log chi tiết.
        /// Trả về số PO cũ (null nếu không có PO nào đang đếm).
        /// </summary>
        private string? LogPoSwitchIfEarly(string newPo)
        {
            var old = _poTimerState;
            if (old is null) return null;   // PO trước đã KẾT THÚC → bình thường

            var now = DateTime.Now;
            var total = old.EndAt - old.StartedAt;
            var elapsed = now - old.StartedAt;
            var remaining = old.EndAt - now;
            var percent = total.TotalSeconds > 0 ? elapsed.TotalSeconds / total.TotalSeconds : 0;

            string status = remaining > TimeSpan.Zero
                ? $"CHƯA ĐỦ GIỜ — còn thiếu {FormatDuration(remaining)} ({remaining.TotalSeconds:0}s), mới làm {percent:P0} thời gian"
                : $"đã đủ giờ (quá {FormatDuration(-remaining)}) nhưng CHƯA bấm KẾT THÚC";

            if (old.Po == newPo)
                AppLog.Write($"{EarlySwitchTag} Quét LẠI đúng PO đang đếm {newPo} | {status}");
            else
                AppLog.Write($"{EarlySwitchTag} Quét PO mới {newPo} khi PO cũ {old.Po} {status}");

            AppLog.Write($"{EarlySwitchTag}   PO cũ {old.Po}: {old.Formula} = {FormatDuration(total)}" +
                         $" | bắt đầu {old.StartedAt:dd/MM HH:mm:ss} | đủ giờ lúc {old.EndAt:dd/MM HH:mm:ss}" +
                         $" | đã làm {FormatDuration(elapsed)} | lúc quét {now:HH:mm:ss}");
            AppLog.Write($"{EarlySwitchTag}   Người quét: MSNV \"{txtMsnv.Text.Trim()}\" | Terminal \"{txtTerminalId.Text.Trim()}\"" +
                         $" | tab \"{SelectedTab?.Title ?? "?"}\" | cửa sổ KẾT THÚC đang mở: {(_poFinishPrompt is not null ? "có" : "không")}" +
                         $" | app đang chạy PO khác: {(_busy ? "có" : "không")}");

            // Ghi thêm vào error_log.txt để dễ tìm
            ErrorLog.Write("ĐỔI PO SỚM",
                $"PO cũ {old.Po} {status} | quét PO {newPo} | MSNV {txtMsnv.Text.Trim()} | đủ giờ lúc {old.EndAt:HH:mm:ss}");
            return old.Po;
        }

        private void PoTimerTick()
        {
            var state = _poTimerState;
            if (state is null)
            {
                _poTimer.Stop();
                return;
            }

            var remaining = state.EndAt - DateTime.Now;
            if (remaining > TimeSpan.Zero)
            {
                lblPoTimerCaption.Text = $"PO còn lại ({state.GoodCount} × {state.Sps.ToString("0.####", CultureInfo.InvariantCulture)}s{state.ExtraText} + {ExtraSeconds}s)";
                lblPoRemaining.Text = FormatDuration(remaining);
                return;
            }

            // Hết giờ: GIỮ trạng thái (POFinish vẫn khóa) cho đến khi người dùng bấm KẾT THÚC ở cửa sổ góc phải.
            // Trong lúc chờ: đếm thời gian quá giờ; bấm CHƯA XONG thì vài phút sau nhắc lại.
            var overtime = -remaining;
            lblPoTimerCaption.Text = $"PO {state.Po} đã đủ giờ — chờ bấm KẾT THÚC";
            lblPoRemaining.Text = "Quá giờ +" + FormatDuration(overtime);

            if (_poFinishPrompt is not null)
                _poFinishPrompt.SetOvertime(overtime);
            else if (DateTime.Now >= _poPromptSnoozeUntil)
                ShowPoFinishPrompt(state);
        }

        // ===== Cửa sổ góc phải: CHƯA XONG / KẾT THÚC =====

        /// <summary>Bấm CHƯA XONG → sau bao lâu thì hiện lại cửa sổ nhắc.</summary>
        private static readonly TimeSpan PoPromptSnooze = TimeSpan.FromMinutes(5);

        private PoFinishPromptWindow? _poFinishPrompt;
        private DateTime _poPromptSnoozeUntil = DateTime.MinValue;

        private void ShowPoFinishPrompt(PoTimerState state)
        {
            if (_poFinishPrompt is not null) return;

            SystemSounds.Exclamation.Play();
            var total = state.EndAt - state.StartedAt;
            var prompt = new PoFinishPromptWindow(state.Po,
                $"GOODCNT {state.Formula} = {FormatDuration(total)}\n" +
                $"Bắt đầu {state.StartedAt:HH:mm:ss} — đủ giờ lúc {state.EndAt:HH:mm:ss}");
            prompt.SetOvertime(DateTime.Now - state.EndAt);
            prompt.Closed += (_, _) =>
            {
                if (_poFinishPrompt != prompt) return;
                _poFinishPrompt = null;
                if (prompt.Finished) FinishPo(state.Po);
                else
                {
                    _poPromptSnoozeUntil = DateTime.Now + PoPromptSnooze;
                    SetStatus($"PO {state.Po} chưa xong — sẽ nhắc lại lúc {_poPromptSnoozeUntil:HH:mm}. POFinish vẫn khóa.");
                }
                Activate();          // trả focus về app để máy quét nhập đúng chỗ
                txtPO.Focus();
            };
            _poFinishPrompt = prompt;
            prompt.Show();
            SetStatus($"Đã đủ thời gian cho PO {state.Po} — làm xong thì bấm KẾT THÚC ở góc phải  ({DateTime.Now:HH:mm:ss})");
        }

        /// <summary>Người dùng bấm KẾT THÚC: bỏ đếm giờ PO và mở khóa nút POFinish trên web.</summary>
        private void FinishPo(string po)
        {
            if (_poTimerState?.Po != po) return;   // đã sang PO khác
            _poTimerState = null;
            _poTimer.Stop();
            SavePoTimer(null);
            UpdatePoFinishLock();
            lblPoTimerCaption.Text = "Thời gian PO";
            lblPoRemaining.Text = $"Đã kết thúc ({po})";
            SetStatus($"PO {po}: đã bấm KẾT THÚC — nút POFinish trên web đã mở  ({DateTime.Now:HH:mm:ss})");
        }

        /// <summary>Đóng cửa sổ nhắc của PO cũ (khi bắt đầu PO mới) mà không coi là CHƯA XONG/KẾT THÚC.</summary>
        private void ClosePoFinishPrompt()
        {
            var prompt = _poFinishPrompt;
            _poFinishPrompt = null;
            prompt?.Close();
            _poPromptSnoozeUntil = DateTime.MinValue;
        }

        private static void SavePoTimer(PoTimerState? state)
        {
            try
            {
                if (state is null)
                {
                    if (File.Exists(PoTimerFile)) File.Delete(PoTimerFile);
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(PoTimerFile)!);
                File.WriteAllText(PoTimerFile, JsonSerializer.Serialize(state));
            }
            catch
            {
                // không lưu được thì vẫn đếm bình thường trong lúc app đang mở
            }
        }

        private static string FormatDuration(TimeSpan t) =>
            $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
    }
}
