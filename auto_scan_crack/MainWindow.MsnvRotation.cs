using System.IO;
using System.Media;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Threading;

namespace auto_scan_crack
{
    /// <summary>
    /// Luân phiên nhân viên: mỗi MSNV chỉ có hiệu lực 2 tiếng kể từ lúc quét.
    /// Hết 2 tiếng → thông báo toàn màn hình, không cho quét PO cho đến khi quét MSNV KHÁC MSNV hiện tại.
    /// Vd: 8h quét 112 → 10h phải quét người khác (113) → 12h quét lại 112 được.
    /// - Quét lại đúng MSNV đang dùng trước khi hết giờ: vẫn nhận nhưng KHÔNG tính lại 2 tiếng (tránh lách luật).
    /// - Quét MSNV khác: đổi người lúc nào cũng được, NHƯNG người vào phải đã nghỉ đủ 2 tiếng
    ///   (kể từ lúc bị đổi ra) hoặc chưa làm lần nào; chưa nghỉ đủ → chặn, báo giờ được làm lại.
    /// - Người đang làm bị đổi ra → bắt đầu tính giờ nghỉ (lưu msnv_rest.json).
    /// Giờ quét được lưu ra file để tắt/mở lại app vẫn tính tiếp.
    /// </summary>
    public partial class MainWindow
    {
        private static readonly TimeSpan MsnvValidity = TimeSpan.FromHours(2);

        private static readonly string MsnvStateFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "msnv_state.json");

        private sealed record MsnvState(string Msnv, DateTime ScannedAt);

        private readonly DispatcherTimer _msnvTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private MsnvState? _msnvState;
        private bool _msnvExpiredNotified;

        // Ô MSNV nền tối chữ vàng; hết giờ → nền đỏ đậm chữ trắng cho nổi bật
        private static readonly Brush MsnvExpiredBrush = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));
        private static readonly Brush MsnvNormalForeground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F));

        private void SetMsnvExpiredLook(bool expired)
        {
            txtMsnv.Background = expired ? MsnvExpiredBrush : Brushes.Transparent;
            txtMsnv.Foreground = expired ? Brushes.White : MsnvNormalForeground;
        }

        private bool IsMsnvExpired => _msnvState is { } s && DateTime.Now - s.ScannedAt >= MsnvValidity;

        /// <summary>Gọi 1 lần khi mở app (sau khi đã nạp MSNV vào ô): khôi phục giờ quét MSNV.</summary>
        private void InitMsnvRotation()
        {
            try
            {
                if (File.Exists(MsnvStateFile))
                    _msnvState = JsonSerializer.Deserialize<MsnvState>(File.ReadAllText(MsnvStateFile));
            }
            catch
            {
                _msnvState = null;   // file hỏng → coi như vừa quét
            }

            var msnv = txtMsnv.Text.Trim();
            if (msnv.Length == 0)
                _msnvState = null;
            else if (_msnvState is null || _msnvState.Msnv != msnv)
            {
                // Bản cũ chưa lưu giờ quét → tính từ lúc mở app
                _msnvState = new MsnvState(msnv, DateTime.Now);
                SaveMsnvState();
            }

            _msnvTimer.Tick += (_, _) => MsnvTimerTick();
            _msnvTimer.Start();
            MsnvTimerTick();   // đã quá 2 tiếng trong lúc tắt app → nhắc ngay
        }

        /// <summary>Quét được 1 MSNV (4–5 chữ số). Hết giờ mà quét lại đúng người cũ thì báo lỗi, không nhận.</summary>
        private void OnMsnvScanned(string code)
        {
            var current = _msnvState;

            if (current is not null && code == current.Msnv)
            {
                if (IsMsnvExpired)
                {
                    ShowError("PHẢI ĐỔI NHÂN VIÊN",
                        $"MSNV {code} đã làm đủ {MsnvValidity.TotalHours:0} tiếng (từ {current.ScannedAt:HH:mm}).\n" +
                        $"Vui lòng quét mã nhân viên KHÁC (không phải {code}).", txtPO);
                    return;
                }
                // Cùng người, chưa hết giờ → giữ nguyên giờ bắt đầu
                SetStatus($"MSNV {code} vẫn đang dùng — còn {FormatDuration(current.ScannedAt + MsnvValidity - DateTime.Now)} đến lượt đổi người.");
                txtPO.Focus();
                return;
            }

            // MSNV KHÁC: đổi người lúc nào cũng được, nhưng người vào phải đã NGHỈ đủ 2 tiếng (hoặc chưa làm lần nào)
            var now = DateTime.Now;
            if (GetMsnvLastEnded(code) is { } endedAt && now - endedAt < MsnvRestRequired)
            {
                var rested = now - endedAt;
                var canWorkAt = endedAt + MsnvRestRequired;
                AppLog.Write($"CHẶN MSNV {code}: mới nghỉ {FormatDuration(rested)} (nghỉ từ {endedAt:HH:mm}), " +
                             $"cần nghỉ đủ {MsnvRestRequired.TotalHours:0} tiếng → được làm lại lúc {canWorkAt:HH:mm}" +
                             (current is null ? "" : $" | MSNV đang dùng: {current.Msnv}"));
                ShowError("NHÂN VIÊN CHƯA NGHỈ ĐỦ 2 TIẾNG",
                    $"MSNV {code} mới nghỉ {FormatDuration(rested)} (từ {endedAt:HH:mm}).\n" +
                    $"Cần nghỉ đủ {MsnvRestRequired.TotalHours:0} tiếng — được làm lại lúc {canWorkAt:HH:mm}.\n" +
                    "Vui lòng quét mã nhân viên khác.", txtPO);
                return;
            }

            // Người đang làm (nếu có) bắt đầu nghỉ từ lúc này
            if (current is not null)
            {
                SetMsnvLastEnded(current.Msnv, now);
                AppLog.Write($"Đổi nhân viên: {current.Msnv} → {code} | {current.Msnv} làm từ {current.ScannedAt:HH:mm} " +
                             $"({FormatDuration(now - current.ScannedAt)}), bắt đầu nghỉ lúc {now:HH:mm}");
            }

            txtMsnv.Text = code;
            SaveText(MsnvFile, code, "MSNV");
            _msnvState = new MsnvState(code, DateTime.Now);
            _msnvExpiredNotified = false;
            SaveMsnvState();
            MsnvTimerTick();
            SetStatus($"Đã quét MSNV: {code}  ({DateTime.Now:HH:mm:ss}) — đổi người lúc {_msnvState.ScannedAt + MsnvValidity:HH:mm}");
            txtPO.Focus();
        }

        private void MsnvTimerTick()
        {
            var state = _msnvState;
            if (state is null)
            {
                lblMsnvRemaining.Text = "—";
                SetMsnvExpiredLook(false);
                return;
            }

            var remaining = state.ScannedAt + MsnvValidity - DateTime.Now;
            if (remaining > TimeSpan.Zero)
            {
                lblMsnvCaption.Text = $"Đổi NV lúc {state.ScannedAt + MsnvValidity:HH:mm}";
                lblMsnvRemaining.Text = FormatDuration(remaining);
                SetMsnvExpiredLook(false);
                return;
            }

            lblMsnvCaption.Text = "Đổi nhân viên";
            lblMsnvRemaining.Text = "ĐẾN GIỜ ĐỔI";
            SetMsnvExpiredLook(true);

            if (!_msnvExpiredNotified)
            {
                _msnvExpiredNotified = true;
                ShowMsnvRotationReminder(state);
            }
        }

        private void ShowMsnvRotationReminder(MsnvState state)
        {
            SystemSounds.Exclamation.Play();
            var reminder = new AlertWindow(
                "ĐẾN GIỜ ĐỔI NHÂN VIÊN",
                $"MSNV {state.Msnv} đã làm đủ {MsnvValidity.TotalHours:0} tiếng (từ {state.ScannedAt:HH:mm}).\n" +
                $"Vui lòng quét mã nhân viên KHÁC (không phải {state.Msnv}).\n" +
                "Chưa đổi nhân viên thì không quét được PO.",
                autoCloseSeconds: 0,            // không tự đóng, phải bấm ĐÓNG
                backgroundColor: "#6A1B9A");
            reminder.Closed += (_, _) =>
            {
                Activate();
                txtPO.Focus();
            };
            reminder.Show();
            SetStatus($"Đến giờ đổi nhân viên: quét MSNV khác {state.Msnv}  ({DateTime.Now:HH:mm:ss})");
        }

        // ===== Thời gian nghỉ của từng MSNV =====

        /// <summary>MSNV phải nghỉ ít nhất khoảng này (kể từ lúc bị đổi ra) mới được quét vào làm lại.</summary>
        private static readonly TimeSpan MsnvRestRequired = TimeSpan.FromHours(2);

        private static readonly string MsnvRestFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "msnv_rest.json");

        /// <summary>MSNV → lúc bắt đầu nghỉ (bị đổi sang người khác).</summary>
        private Dictionary<string, DateTime>? _msnvLastEnded;

        private Dictionary<string, DateTime> MsnvLastEnded
        {
            get
            {
                if (_msnvLastEnded is not null) return _msnvLastEnded;
                try
                {
                    if (File.Exists(MsnvRestFile))
                        _msnvLastEnded = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(MsnvRestFile));
                }
                catch
                {
                    // file hỏng → coi như chưa ai nghỉ
                }
                return _msnvLastEnded ??= new Dictionary<string, DateTime>();
            }
        }

        private DateTime? GetMsnvLastEnded(string msnv) =>
            MsnvLastEnded.TryGetValue(msnv, out var t) ? t : null;

        private void SetMsnvLastEnded(string msnv, DateTime endedAt)
        {
            var map = MsnvLastEnded;
            map[msnv] = endedAt;
            // Bỏ các mục đã nghỉ quá 1 ngày (không còn ảnh hưởng)
            foreach (var old in map.Where(kv => DateTime.Now - kv.Value > TimeSpan.FromDays(1)).Select(kv => kv.Key).ToList())
                map.Remove(old);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(MsnvRestFile)!);
                File.WriteAllText(MsnvRestFile, JsonSerializer.Serialize(map));
            }
            catch (Exception ex)
            {
                AppLog.Write("Không lưu được thời gian nghỉ của MSNV: " + ex.Message);
            }
        }

        private void SaveMsnvState()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(MsnvStateFile)!);
                File.WriteAllText(MsnvStateFile, JsonSerializer.Serialize(_msnvState));
            }
            catch
            {
                // không lưu được thì vẫn tính giờ bình thường trong lúc app đang mở
            }
        }
    }
}
