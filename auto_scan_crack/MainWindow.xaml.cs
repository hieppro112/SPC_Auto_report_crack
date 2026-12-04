using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;

namespace auto_scan_crack
{
    public partial class MainWindow : Window
    {
        private const string HomeUrl = "http://10.4.24.117:8441/Login.aspx";

        // Lưu cookie / phiên đăng nhập cố định để mở lại app không phải đăng nhập lại
        private static readonly string UserDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "WebView2");

        // Terminal ID lưu riêng theo từng máy
        private static readonly string TerminalIdFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "terminal_id.txt");

        // MSNV (mã số nhân viên) lưu lại cho lần mở app sau
        private static readonly string MsnvFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "auto_scan_crack", "msnv.txt");

        private bool _busy;   // đang chạy tự động → bỏ qua lần quét chồng lên

        public MainWindow()
        {
            InitializeComponent();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            AppLog.CleanupOld();
            AppLog.Write($"=== KHỞI ĐỘNG | Ver {AppLog.AppVersion} | PC {Environment.MachineName} | user {Environment.UserName} ===");

            LoadTerminalId();
            txtMsnv.Text = LoadText(MsnvFile, "MSNV");
            AppLog.Write($"Đã nạp: Terminal ID \"{txtTerminalId.Text}\" | MSNV \"{txtMsnv.Text}\"");
            InitMsnvRotation();
            InitPoTimer();
            InitCrackIdleTimer();
            // Mã quét/gõ được tự phân loại dù con trỏ ở ô nào → luôn để con trỏ ở ô QUÉT MÃ cho dễ thấy
            txtPO.Focus();
            await InitBrowserTabsAsync();

            if (string.IsNullOrWhiteSpace(txtTerminalId.Text) || string.IsNullOrWhiteSpace(txtMsnv.Text))
                SetStatus("Quét mã máy (TRTB…) và MSNV trước khi quét PO.");
        }

        // ===== Quét PO =====

        // Mọi phím gõ/quét trong app (con trỏ ở ô nào cũng vậy) đều gom vào bộ đệm này, hiện ở ô QUÉT MÃ;
        // nhấn Enter thì phân loại mã (mã máy / MSNV / PO) rồi đưa vào đúng chỗ.
        private readonly System.Text.StringBuilder _scanBuffer = new();
        private DateTime _lastScanKeyAt = DateTime.MinValue;

        // Ngừng gõ quá lâu thì coi phần đã gõ là bỏ dở → bắt đầu mã mới
        private static readonly TimeSpan ScanBufferTimeout = TimeSpan.FromSeconds(3);

        private void Window_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (IsRenamingTab) return;   // đang gõ tên tab → để chữ vào ô đổi tên
            e.Handled = true;   // không cho chữ đi thẳng vào ô đang có con trỏ
            if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;

            var now = DateTime.Now;
            if (now - _lastScanKeyAt > ScanBufferTimeout) _scanBuffer.Clear();
            _lastScanKeyAt = now;

            _scanBuffer.Append(e.Text.ToUpperInvariant());
            ShowScanBuffer();
        }

        private void SubmitScanBuffer()
        {
            var code = _scanBuffer.ToString().Trim();
            ClearScanBuffer();
            if (code.Length > 0)
                HandleScannedCode(code);
        }

        private void ClearScanBuffer()
        {
            _scanBuffer.Clear();
            ShowScanBuffer();
        }

        private void ShowScanBuffer()
        {
            txtPO.Text = _scanBuffer.ToString();
            txtPO.CaretIndex = txtPO.Text.Length;
        }

        /// <summary>Trang web báo về khi máy quét gõ mã (mã máy / MSNV / PO) lúc con trỏ đang ở trong web.</summary>
        private void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
                var root = doc.RootElement;
                switch (root.GetProperty("type").GetString())
                {
                    case "scan":
                        HandleScannedCode(root.GetProperty("code").GetString() ?? "");
                        break;
                    case "poFinishBlocked":
                        OnPoFinishBlocked(root.GetProperty("po").GetString() ?? "");
                        break;
                }
            }
            catch (Exception ex)
            {
                // bỏ qua tin nhắn không đúng định dạng
                AppLog.Write("Bỏ qua tin nhắn từ web không đúng định dạng: " + ex.Message);
            }
        }

        /// <summary>
        /// Phân loại mã vừa quét:
        /// - "TRTB…"     → mã máy: điền vào ô Terminal ID và lưu lại.
        /// - 4–5 chữ số  → MSNV: điền vào ô MSNV và lưu lại.
        /// - 12 chữ số   → PO: bắt đầu chạy tự động.
        /// - Khác        → báo lỗi.
        /// </summary>
        private void HandleScannedCode(string raw)
        {
            var code = raw.Trim().ToUpperInvariant();
            var kind = ScanClassifier.Classify(code);
            AppLog.Write($"Quét mã: \"{code}\" → {kind}");
            switch (kind)
            {
                case ScanKind.Terminal:
                    txtTerminalId.Text = code;
                    SaveTerminalId();
                    SetStatus($"Đã quét mã máy: {code}  ({DateTime.Now:HH:mm:ss})");
                    txtPO.Focus();
                    break;

                case ScanKind.Msnv:
                    OnMsnvScanned(code);   // luân phiên nhân viên mỗi 2 tiếng (MainWindow.MsnvRotation.cs)
                    break;

                case ScanKind.Po:
                    _ = HandlePoScannedAsync(code);
                    break;

                default:
                    ShowError("MÃ KHÔNG HỢP LỆ",
                        $"Mã \"{code}\" không phải mã máy (TRTB…), MSNV (4–5 chữ số) hay PO (12 chữ số).", txtPO);
                    break;
            }
        }

        /// <summary>
        /// Quét xong 1 mã PO (12 ký tự): xóa ô TerminalID trên web, gõ Terminal ID, chọn Shift, chờ AttendanceDate rồi nhấn Login,
        /// chờ trang Operator entry rồi nhập MSNV, chờ #lblPO rồi nhập số PO;
        /// cuối cùng chờ 10s rồi nhập PO vào WorkSupportSystem (chưa mở thì báo lỗi).
        /// </summary>
        private async Task HandlePoScannedAsync(string po)
        {
            po = po.Trim().ToUpperInvariant();
            if (ScanClassifier.Classify(po) != ScanKind.Po) return;

            // Mỗi lần quét PO: kiểm tra thời lượng video các PO trong 24h → CheckCrackPr (luồng nền)
            CrackChecker.RunInBackground($"quét PO {po}", txtMsnv.Text.Trim());
            RestartCrackIdleTimer();   // đếm lại 5 phút

            // PO cũ còn đang đếm giờ (chưa đủ giờ / chưa bấm KẾT THÚC) mà nhân viên đưa PO khác vào → log chi tiết
            var earlyOldPo = LogPoSwitchIfEarly(po);

            // PO cũ CHƯA ĐỦ GIỜ → chặn, không cho chạy PO mới (kể cả quét lại đúng PO đó để đếm lại từ đầu).
            // PO cũ đã đủ giờ nhưng chưa bấm KẾT THÚC → vẫn cho chạy (chỉ ghi log ở trên).
            if (_poTimerState is { } running && running.EndAt > DateTime.Now)
            {
                var left = running.EndAt - DateTime.Now;
                AppLog.Write($"{EarlySwitchTag} ĐÃ CHẶN quét PO {po}: PO {running.Po} còn thiếu {FormatDuration(left)} (đủ giờ lúc {running.EndAt:HH:mm:ss})");
                ShowError("CHƯA ĐỦ THỜI GIAN PO ĐANG LÀM",
                    running.Po == po
                        ? $"PO {po} đang được đếm giờ, còn {FormatDuration(left)} nữa mới đủ (lúc {running.EndAt:HH:mm:ss}).\n" +
                          "Không cần quét lại PO này."
                        : $"PO {running.Po} còn {FormatDuration(left)} nữa mới đủ thời gian (lúc {running.EndAt:HH:mm:ss}).\n" +
                          $"Chưa được chuyển sang PO {po}. Vui lòng làm xong PO {running.Po} trước.",
                    txtPO);
                return;
            }

            if (_busy)
            {
                ShowError("ĐANG CHẠY PO KHÁC", $"PO {lblCurrentPO.Text} đang chạy. Vui lòng đợi xong rồi mới quét PO {po}.");
                return;
            }

            // Chế độ CHẠY LẠI ĐƠN: không thao tác web, chỉ nhập PO vào WorkSupportSystem và tính giờ lại
            if (IsRerunMode)
            {
                await RunRerunPoAsync(po, earlyOldPo);
                return;
            }

            var terminalId = txtTerminalId.Text.Trim();
            if (terminalId.Length == 0)
            {
                ShowError("CHƯA NHẬP TERMINAL ID", "Vui lòng quét mã máy (TRTB…) ở ô QUÉT MÃ trước khi quét PO.", txtPO);
                return;
            }
            var msnv = txtMsnv.Text.Trim();
            if (msnv.Length == 0)
            {
                ShowError("CHƯA NHẬP MSNV", "Vui lòng quét MSNV ở ô QUÉT MÃ trước khi quét PO.", txtPO);
                return;
            }
            if (IsMsnvExpired)
            {
                ShowError("ĐẾN GIỜ ĐỔI NHÂN VIÊN",
                    $"MSNV {msnv} đã làm đủ {MsnvValidity.TotalHours:0} tiếng.\n" +
                    $"Vui lòng quét mã nhân viên KHÁC (không phải {msnv}) rồi mới quét PO {po}.", txtPO);
                return;
            }
            // Tự động click/nhập trên tab trình duyệt đang được chọn
            var tab = SelectedTab;
            if (tab?.Automation is not { } automation)
            {
                ShowError("TRÌNH DUYỆT CHƯA SẴN SÀNG",
                    $"{tab?.Title ?? "Tab"} chưa tải xong. Vui lòng chờ trang web tải xong rồi quét lại PO.", txtPO);
                return;
            }
            AppLog.Write($"===== BẮT ĐẦU PO {po} | {tab.Title} | Terminal \"{terminalId}\" | MSNV \"{msnv}\" =====");
            var poStartedAt = DateTime.Now;
            _busy = true;
            _lastPoTab = tab;   // nhớ tab đã chạy PO → lúc KẾT THÚC bấm POFinish trên tab này trước
            CrackChecker.RememberEmployee(po, msnv);   // ghi IdEmployee đúng người chạy PO
            LockTabs(tab);
            lblCurrentPO.Text = po;
            // Lớp phủ "đang thao tác" trên vùng web: người dùng biết app đang chạy và không bấm thêm vào web
            ShowBusyOverlay($"{tab.Title} — PO {po}");

            // Báo xanh 2 giây: đã bắt đầu chạy, không quét thêm PO
            ShowInfo("BẮT ĐẦU CHẠY PO", $"PO: {po} — {tab.Title}\nVui lòng không quét thêm PO cho đến khi hoàn tất.", 2);

            SetStatus($"[{tab.Title}] Đã quét PO: {po} — đang điền Terminal ID, chọn Shift, Login, nhập MSNV và PO...");
            try
            {
                tab.View.Focus();   // để phím gõ tự động đi vào trang web của tab này
                // Ca làm theo giờ hiện tại: 06:00–17:59 chọn 1S, 18:00–05:59 sáng hôm sau chọn 2S
                var shift = WebAutomation.ShiftFor(DateTime.Now);
                SetStatus($"[{tab.Title}] Đã quét PO: {po} — Shift {shift} — đang điền Terminal ID, chọn Shift, Login, nhập MSNV và PO...");
                var error = await automation.RunAsync(terminalId, msnv, po, shift);
                if (error is null)
                {
                    SetStatus($"[{tab.Title}] PO: {po} | Đã Login (Terminal \"{terminalId}\"), nhập MSNV \"{msnv}\" và nhập PO  ({DateTime.Now:HH:mm:ss})");
                    await SendPoToWorkSupportAsync(po);
                }
                else
                    ShowError("LỖI TỰ ĐỘNG", $"PO: {po} — {tab.Title}\n{error}");
            }
            catch (Exception ex)
            {
                AppLog.Write($"LỖI TỰ ĐỘNG (chi tiết) | PO {po} | {ex}");
                ShowError("LỖI TỰ ĐỘNG", $"PO: {po} — {tab.Title}\n{ex.Message}");
            }
            finally
            {
                _busy = false;
                LockTabs(null);
                HideBusyOverlay();

                // Có PO cũ chưa xong nhưng PO mới không bắt đầu đếm được (lỗi web / WorkSupportSystem / DB)
                if (earlyOldPo is not null && earlyOldPo != po && _poTimerState?.Po == earlyOldPo)
                    AppLog.Write($"{EarlySwitchTag} PO mới {po} KHÔNG bắt đầu đếm giờ được → PO cũ {earlyOldPo} vẫn tiếp tục đếm (đủ giờ lúc {_poTimerState.EndAt:HH:mm:ss})");

                AppLog.Write($"===== KẾT THÚC CHẠY PO {po} | {(DateTime.Now - poStartedAt).TotalSeconds:0.0}s =====");
            }
        }

        // ===== Chế độ CHẠY LẠI ĐƠN =====

        /// <summary>Chạy lại đơn: chờ ít hơn trước khi nhập PO vào WorkSupportSystem (không phải chờ web xử lý).</summary>
        private const int RerunWorkSupportDelaySeconds = 3;

        private bool IsRerunMode => btnRerunMode.IsChecked == true;

        private void BtnRerunMode_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                // Đang chạy PO → không cho đổi chế độ giữa chừng
                btnRerunMode.IsChecked = !btnRerunMode.IsChecked;
                SetStatus($"Đang chạy PO {lblCurrentPO.Text}, chờ xong rồi mới đổi chế độ Chạy lại đơn.");
                txtPO.Focus();
                return;
            }

            btnRerunMode.Content = IsRerunMode ? "↻ Chạy lại đơn: BẬT" : "↻ Chạy lại đơn: TẮT";
            AppLog.Write($"Chế độ CHẠY LẠI ĐƠN: {(IsRerunMode ? "BẬT" : "TẮT")} (user Windows {Environment.UserName})");
            SetStatus(IsRerunMode
                ? "Đã BẬT Chạy lại đơn: quét PO chỉ nhập vào WorkSupportSystem và tính giờ lại, không thao tác trên web."
                : "Đã TẮT Chạy lại đơn: quét PO chạy đầy đủ (web → WorkSupportSystem → tính giờ).");
            txtPO.Focus();
        }

        /// <summary>
        /// Chạy lại đơn: bỏ qua toàn bộ thao tác web (Terminal ID, Shift, Login, MSNV, PO trên web),
        /// chỉ nhập PO vào WorkSupportSystem rồi lấy GOODCNT và tính giờ lại như bình thường.
        /// </summary>
        private async Task RunRerunPoAsync(string po, string? earlyOldPo)
        {
            AppLog.Write($"===== CHẠY LẠI ĐƠN {po} (không thao tác web) | MSNV \"{txtMsnv.Text.Trim()}\" =====");
            var startedAt = DateTime.Now;
            _busy = true;
            lblCurrentPO.Text = po;
            CrackChecker.RememberEmployee(po, txtMsnv.Text.Trim());   // ghi IdEmployee đúng người chạy PO
            ShowInfo("CHẠY LẠI ĐƠN", $"PO: {po}\nKhông thao tác web — chỉ nhập PO vào WorkSupportSystem và tính giờ lại.", 2);
            SetStatus($"[Chạy lại đơn] PO: {po} — bỏ qua web, chuẩn bị nhập PO vào WorkSupportSystem...");
            try
            {
                await SendPoToWorkSupportAsync(po, RerunWorkSupportDelaySeconds);
            }
            catch (Exception ex)
            {
                AppLog.Write($"LỖI CHẠY LẠI ĐƠN (chi tiết) | PO {po} | {ex}");
                ShowError("LỖI CHẠY LẠI ĐƠN", $"PO: {po}\n{ex.Message}");
            }
            finally
            {
                _busy = false;
                if (earlyOldPo is not null && earlyOldPo != po && _poTimerState?.Po == earlyOldPo)
                    AppLog.Write($"{EarlySwitchTag} PO mới {po} KHÔNG bắt đầu đếm giờ được → PO cũ {earlyOldPo} vẫn tiếp tục đếm (đủ giờ lúc {_poTimerState.EndAt:HH:mm:ss})");
                AppLog.Write($"===== KẾT THÚC CHẠY LẠI ĐƠN {po} | {(DateTime.Now - startedAt).TotalSeconds:0.0}s =====");
            }
        }

        // ===== Tự kiểm tra video khi không quét PO =====

        /// <summary>Không quét PO trong khoảng này → tự chạy kiểm tra video (lặp lại mỗi 5 phút cho đến khi có PO mới).</summary>
        private static readonly TimeSpan CrackIdleInterval = TimeSpan.FromMinutes(5);

        private readonly System.Windows.Threading.DispatcherTimer _crackIdleTimer = new() { Interval = CrackIdleInterval };

        private void InitCrackIdleTimer()
        {
            _crackIdleTimer.Tick += (_, _) =>
                CrackChecker.RunInBackground($"tự động – {CrackIdleInterval.TotalMinutes:0} phút không quét PO", txtMsnv.Text.Trim());
            _crackIdleTimer.Start();
            AppLog.Write($"[Crack] Tự kiểm tra video sau mỗi {CrackIdleInterval.TotalMinutes:0} phút không quét PO");
        }

        /// <summary>Có PO mới được quét → đếm lại từ đầu 5 phút.</summary>
        private void RestartCrackIdleTimer()
        {
            _crackIdleTimer.Stop();
            _crackIdleTimer.Start();
        }

        // ===== WorkSupportSystem =====

        private const int WorkSupportDelaySeconds = 10;

        /// <summary>
        /// Web xong → nhập PO vào WorkSupportSystem: đang mở thì chờ 10s, đưa cửa sổ lên trước, gõ PO + Enter;
        /// chưa mở thì hiện cảnh báo yêu cầu người dùng mở.
        /// </summary>
        private async Task SendPoToWorkSupportAsync(string po, int delaySeconds = WorkSupportDelaySeconds)
        {
            if (WorkSupportApp.FindRunning() is null)
            {
                ShowError("CHƯA MỞ WORKSUPPORTSYSTEM",
                    $"Vui lòng mở WorkSupportSystem (加工支援システム) rồi nhập PO {po}.", txtPO);
                return;
            }

            AppLog.Write($"PO {po} | WorkSupportSystem đang chạy — chờ {delaySeconds}s rồi nhập PO");
            for (int s = delaySeconds; s > 0; s--)
            {
                // đếm ngược từng giây chỉ hiện trên màn hình, không ghi log (tránh 10 dòng lặp)
                SetStatus($"PO: {po} | Sẽ nhập PO vào WorkSupportSystem sau {s} giây...", log: false);
                await Task.Delay(1000);
            }

            // Kiểm tra lại: trong 10s người dùng có thể đã tắt app
            using var process = WorkSupportApp.FindRunning();
            if (process is null)
            {
                ShowError("CHƯA MỞ WORKSUPPORTSYSTEM",
                    $"WorkSupportSystem đã bị tắt. Vui lòng mở lại rồi nhập PO {po}.", txtPO);
                return;
            }

            var hwnd = WorkSupportApp.FindMainWindow(process);
            if (hwnd == IntPtr.Zero)
            {
                ShowError("KHÔNG TÌM THẤY CỬA SỔ WORKSUPPORTSYSTEM",
                    $"WorkSupportSystem đang chạy nhưng không có cửa sổ. Vui lòng mở cửa sổ rồi nhập PO {po}.", txtPO);
                return;
            }

            // Chỉ gõ khi chắc chắn WorkSupportSystem đang nhận bàn phím, tránh gõ nhầm vào app khác
            if (!WorkSupportApp.BringToFront(hwnd, process.Id))
            {
                ShowError("KHÔNG ĐƯA ĐƯỢC WORKSUPPORTSYSTEM LÊN TRƯỚC",
                    $"Vui lòng bấm vào cửa sổ WorkSupportSystem rồi nhập PO {po}.", txtPO);
                return;
            }

            AppLog.Write($"PO {po} | Đã đưa WorkSupportSystem lên trước (PID {process.Id}) — gõ PO + Enter");
            await Task.Delay(300);
            await WorkSupportApp.TypeTextAsync(po);
            await Task.Delay(100);
            WorkSupportApp.PressEnter();

            SetStatus($"PO: {po} | Đã nhập PO vào WorkSupportSystem  ({DateTime.Now:HH:mm:ss})");

            // Xong thao tác với WorkSupportSystem → lấy GOODCNT và bắt đầu đếm giờ cho PO từ lúc này
            await StartPoTimerAsync(po, DateTime.Now);
        }

        // ===== Terminal ID =====

        private void LoadTerminalId()
        {
            try
            {
                if (File.Exists(TerminalIdFile))
                    txtTerminalId.Text = File.ReadAllText(TerminalIdFile).Trim();
            }
            catch (Exception ex)
            {
                SetStatus("Không đọc được Terminal ID đã lưu: " + ex.Message);
            }
        }

        private void SaveTerminalId()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TerminalIdFile)!);
                File.WriteAllText(TerminalIdFile, txtTerminalId.Text.Trim());
            }
            catch (Exception ex)
            {
                SetStatus("Không lưu được Terminal ID: " + ex.Message);
            }
        }

        // ===== MSNV =====

        private string LoadText(string file, string name)
        {
            try
            {
                return File.Exists(file) ? File.ReadAllText(file).Trim() : string.Empty;
            }
            catch (Exception ex)
            {
                SetStatus($"Không đọc được {name} đã lưu: " + ex.Message);
                return string.Empty;
            }
        }

        private void SaveText(string file, string value, string name)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, value.Trim());
            }
            catch (Exception ex)
            {
                SetStatus($"Không lưu được {name}: " + ex.Message);
            }
        }

        // ===== Phím tắt & nút =====

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (IsRenamingTab) return;   // Enter/Esc/Backspace dành cho ô đổi tên tab
            switch (e.Key)
            {
                case Key.Enter:         // kết thúc 1 mã (máy quét luôn gửi Enter ở cuối)
                    SubmitScanBuffer();
                    e.Handled = true;
                    break;
                case Key.Back:          // xóa 1 ký tự vừa gõ
                    if (_scanBuffer.Length > 0) _scanBuffer.Length--;
                    ShowScanBuffer();
                    e.Handled = true;
                    break;
                case Key.Escape:        // bỏ mã đang gõ dở
                    ClearScanBuffer();
                    e.Handled = true;
                    break;
                case Key.F2:            // đưa con trỏ về ô quét mã
                    txtPO.Focus();
                    e.Handled = true;
                    break;
                case Key.F5:
                    SelectedTab?.View.CoreWebView2?.Reload();
                    e.Handled = true;
                    break;
            }
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            var core = SelectedTab?.View.CoreWebView2;
            if (core?.CanGoBack == true) core.GoBack();
        }

        private void BtnReload_Click(object sender, RoutedEventArgs e) => SelectedTab?.View.CoreWebView2?.Reload();

        private void BtnHome_Click(object sender, RoutedEventArgs e) => SelectedTab?.View.CoreWebView2?.Navigate(HomeUrl);

        /// <summary>Bấm vào ô chỉ hiển thị (Terminal ID / MSNV) → đưa con trỏ về ô QUÉT MÃ, nhắc người dùng quét ở đó.</summary>
        private void DisplayOnlyField_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            txtPO.Focus();
            SetStatus("Ô Terminal ID / MSNV chỉ để hiển thị — cứ quét mã (mã máy, MSNV, PO), app tự đưa vào đúng ô.");
        }

        /// <summary>Cập nhật thanh trạng thái; mặc định ghi luôn vào log (log: false cho dòng lặp như đếm ngược).</summary>
        private void SetStatus(string text, bool log = true)
        {
            lblStatus.Text = text;
            _busyOverlay?.SetDetail(text);   // đang chạy PO → hiện bước đang làm trên lớp phủ
            if (log) AppLog.Write(text);
        }

        private AlertWindow? _info;

        /// <summary>Thông báo màu xanh toàn màn hình, tự đóng sau vài giây.</summary>
        private void ShowInfo(string title, string message, int seconds)
        {
            AppLog.Write($"THÔNG BÁO | {title} | {message}");
            _info?.Close();
            var info = new AlertWindow(title, message, seconds, "#2E7D32");
            info.Closed += (_, _) =>
            {
                if (_info == info) _info = null;
                Activate();
                if (_busy) _runningTab?.View.Focus();   // đang tự động → trả focus cho trang web của tab đang chạy
                else txtPO.Focus();
            };
            _info = info;
            info.Show();
        }

        private AlertWindow? _alert;

        /// <summary>
        /// Báo lỗi: ghi lên thanh trạng thái và hiện cảnh báo toàn màn hình
        /// (đóng khi người dùng bấm ĐÓNG / Esc / Enter, hoặc tự đóng sau 5 giây).
        /// Đóng xong thì đưa con trỏ về ô <paramref name="focusAfter"/> nếu có.
        /// </summary>
        private void ShowError(string title, string message, IInputElement? focusAfter = null)
        {
            SetStatus($"{title}: {message.Replace('\n', ' ')}  ({DateTime.Now:HH:mm:ss})", log: false);
            AppLog.Write($"LỖI | {title} | {message}");
            ErrorLog.Write(title, message);   // lưu lại để đọc sau (thông báo tự đóng sau 5 giây)

            _alert?.Close();   // chỉ giữ 1 cảnh báo mới nhất
            // Không đặt Owner: nếu cửa sổ chính bị thu nhỏ thì cảnh báo vẫn hiện
            var alert = new AlertWindow(title, message);
            alert.Closed += (_, _) =>
            {
                if (_alert == alert) _alert = null;
                Activate();
                focusAfter?.Focus();
            };
            _alert = alert;
            alert.Show();
        }
    }
}
