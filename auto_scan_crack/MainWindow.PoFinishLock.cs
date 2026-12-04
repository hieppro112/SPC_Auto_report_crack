namespace auto_scan_crack
{
    /// <summary>
    /// Khóa nút POFinish (#btnPOFinish) trên web khi PO đang đếm giờ chưa đủ thời gian.
    /// Cơ chế: mỗi tab được chèn script khóa (WebAutomation.BuildPoFinishLockScript) kèm số PO và giờ kết thúc.
    /// Script được đăng ký chạy lại mỗi lần trang tải (postback/chuyển trang vẫn giữ khóa)
    /// và áp dụng ngay cho trang đang mở. Hết giờ thì script tự mở khóa; app cũng gỡ script khi PO hết giờ.
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>Gọi khi trạng thái đếm giờ PO thay đổi (bắt đầu / khôi phục / hết giờ): cập nhật khóa cho mọi tab.</summary>
        private void UpdatePoFinishLock()
        {
            foreach (var tab in _tabs)
                _ = ApplyPoFinishLockAsync(tab);
        }

        /// <summary>Đăng ký lại script khóa cho 1 tab theo PO đang đếm giờ (không có PO → bỏ khóa).</summary>
        private async Task ApplyPoFinishLockAsync(BrowserTab tab)
        {
            var core = tab.View.CoreWebView2;
            if (core is null) return;

            var state = _poTimerState;
            var script = state is null
                ? WebAutomation.BuildPoFinishLockScript(null, 0)
                : WebAutomation.BuildPoFinishLockScript(state.Po, new DateTimeOffset(state.EndAt).ToUnixTimeMilliseconds());

            try
            {
                if (tab.PoLockScriptId is { } oldId)
                {
                    core.RemoveScriptToExecuteOnDocumentCreated(oldId);
                    tab.PoLockScriptId = null;
                }
                if (state is not null)
                    tab.PoLockScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(script);

                // Áp dụng ngay cho trang đang mở (khóa hoặc mở khóa)
                await core.ExecuteScriptAsync(script);
            }
            catch
            {
                // tab đã đóng / trình duyệt chưa sẵn sàng → bỏ qua, lần tải trang sau sẽ áp dụng lại
            }
        }

        /// <summary>Tab đã chạy PO gần nhất (chế độ thường) — lúc KẾT THÚC ưu tiên bấm POFinish trên tab này.</summary>
        private BrowserTab? _lastPoTab;

        /// <summary>
        /// Người dùng bấm KẾT THÚC: hiện lại app, gỡ khóa POFinish trên mọi tab (chờ xong),
        /// tìm tab đang có nút #btnPOFinish của PO này rồi tự bấm nút.
        /// Không tìm thấy → báo để người dùng tự bấm.
        /// </summary>
        private async Task ClickPoFinishAfterFinishAsync(string po)
        {
            // 1) Hiện lại app (đang thu nhỏ sau khi bắt đầu tính giờ)
            if (WindowState == System.Windows.WindowState.Minimized)
                WindowState = System.Windows.WindowState.Maximized;
            Activate();

            // 2) Gỡ khóa trên mọi tab và chờ xong, tránh bấm khi script khóa còn chặn
            await Task.WhenAll(_tabs.Select(ApplyPoFinishLockAsync));

            // 3) Tìm tab có nút POFinish: ưu tiên tab đã chạy PO, rồi tab đang chọn, rồi các tab còn lại.
            //    Ưu tiên trang đang hiện đúng số PO; không có thì lấy trang bất kỳ có nút.
            var ordered = new[] { _lastPoTab, SelectedTab }
                .Concat(_tabs)
                .Where(t => t is not null && _tabs.Contains(t))
                .Distinct()
                .Cast<BrowserTab>()
                .ToList();

            var checkScript = $$"""
                (() => {
                  const b = document.querySelector({{System.Text.Json.JsonSerializer.Serialize(WebAutomation.PoFinishButtonSelector)}});
                  if (!b || b.disabled) return 'none';
                  const r = b.getBoundingClientRect();
                  if (!r.width || !r.height) return 'none';
                  return (document.body && document.body.innerText.includes({{System.Text.Json.JsonSerializer.Serialize(po)}})) ? 'po' : 'any';
                })()
                """;

            BrowserTab? target = null, fallback = null;
            foreach (var t in ordered)
            {
                var core = t.View.CoreWebView2;
                if (core is null) continue;
                string res;
                try { res = (await core.ExecuteScriptAsync(checkScript)).Trim('"'); }
                catch { continue; }
                if (res == "po") { target = t; break; }
                if (res == "any" && fallback is null) fallback = t;
            }
            target ??= fallback;

            if (target is null)
            {
                AppLog.Write($"PO {po} | KẾT THÚC: không tìm thấy nút {WebAutomation.PoFinishButtonSelector} trên tab nào → người dùng tự bấm");
                ShowError("KHÔNG TÌM THẤY NÚT POFINISH",
                    $"PO {po} đã KẾT THÚC và nút POFinish đã mở khóa,\nnhưng không thấy nút POFinish trên trang web.\nVui lòng tự bấm POFinish.", txtPO);
                return;
            }

            // 4) Chuyển sang tab đó và bấm nút
            tabBrowsers.SelectedItem = target.Item;
            target.View.Focus();
            try
            {
                var clicked = await target.View.CoreWebView2.ExecuteScriptAsync($$"""
                    (() => {
                      const b = document.querySelector({{System.Text.Json.JsonSerializer.Serialize(WebAutomation.PoFinishButtonSelector)}});
                      if (!b) return false;
                      b.scrollIntoView({ block: 'center' });
                      b.click();
                      return true;
                    })()
                    """);
                if (clicked == "true")
                {
                    AppLog.Write($"PO {po} | KẾT THÚC → đã tự bấm {WebAutomation.PoFinishButtonSelector} trên {target.Title}");
                    SetStatus($"PO {po}: đã KẾT THÚC và tự bấm POFinish trên {target.Title}  ({DateTime.Now:HH:mm:ss})");
                }
                else
                {
                    AppLog.Write($"PO {po} | KẾT THÚC: nút POFinish biến mất trước khi bấm trên {target.Title}");
                    ShowError("KHÔNG BẤM ĐƯỢC POFINISH", $"PO {po}: vui lòng tự bấm POFinish trên {target.Title}.", txtPO);
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"PO {po} | LỖI tự bấm POFinish trên {target.Title}: {ex.Message}");
                ShowError("KHÔNG BẤM ĐƯỢC POFINISH", $"PO {po}: vui lòng tự bấm POFinish trên {target.Title}.\n{ex.Message}", txtPO);
            }
        }

        /// <summary>Trang web báo người dùng vừa bấm POFinish khi còn khóa (chưa đủ giờ, hoặc đủ giờ nhưng chưa bấm KẾT THÚC).</summary>
        private void OnPoFinishBlocked(string po)
        {
            var state = _poTimerState;
            var left = state is not null && state.Po == po ? state.EndAt - DateTime.Now : TimeSpan.Zero;
            if (left > TimeSpan.Zero)
            {
                ShowError("CHƯA ĐỦ THỜI GIAN CHO PO",
                    $"PO: {po}\nCòn {FormatDuration(left)} nữa mới được nhấn POFinish.\n" +
                    "Vui lòng chờ hết thời gian rồi nhấn lại.");
                return;
            }

            // Đã đủ giờ nhưng chưa xác nhận → hiện lại cửa sổ góc phải để người dùng bấm KẾT THÚC
            if (state is not null && state.Po == po)
            {
                _poPromptSnoozeUntil = DateTime.MinValue;
                ShowPoFinishPrompt(state);
            }
            SetStatus($"PO {po} đã đủ giờ — bấm KẾT THÚC ở cửa sổ góc phải rồi mới nhấn được POFinish.");
        }
    }
}
