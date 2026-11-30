using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace auto_scan_crack
{
    /// <summary>
    /// Cửa sổ nhỏ góc dưới bên phải khi PO đã đủ thời gian, có 2 nút:
    /// - KẾT THÚC: người dùng đã làm xong → app mở khóa nút POFinish trên web.
    /// - CHƯA XONG: ẩn đi, app nhắc lại sau vài phút (POFinish vẫn khóa).
    /// Viền nhấp nháy để dễ thấy nhưng không che màn hình, không cướp focus của máy quét.
    /// </summary>
    public partial class PoFinishPromptWindow : Window
    {
        /// <summary>true = KẾT THÚC, false = CHƯA XONG (kể cả đóng cửa sổ bằng cách khác).</summary>
        public bool Finished { get; private set; }

        private readonly DispatcherTimer _blink = new() { Interval = TimeSpan.FromMilliseconds(600) };
        private static readonly Brush BorderOn = new SolidColorBrush(Color.FromRgb(0xE6, 0x51, 0x00));
        private static readonly Brush BorderOff = new SolidColorBrush(Color.FromRgb(0xFF, 0xCC, 0x80));

        public PoFinishPromptWindow(string po, string detail)
        {
            InitializeComponent();
            lblPo.Text = po;
            lblDetail.Text = detail;

            bool on = true;
            _blink.Tick += (_, _) => { on = !on; bd.BorderBrush = on ? BorderOn : BorderOff; };
            Loaded += (_, _) => { PlaceBottomRight(); _blink.Start(); };
            Closed += (_, _) => _blink.Stop();
        }

        public void SetOvertime(TimeSpan overtime) =>
            lblOvertime.Text = $"Quá giờ +{(int)overtime.TotalHours:00}:{overtime.Minutes:00}:{overtime.Seconds:00}";

        private void PlaceBottomRight()
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth;
            Top = area.Bottom - ActualHeight;
        }

        private void BtnNotDone_Click(object sender, RoutedEventArgs e)
        {
            Finished = false;
            Close();
        }

        private void BtnFinish_Click(object sender, RoutedEventArgs e)
        {
            Finished = true;
            Close();
        }
    }
}
