using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Drawing;
using System.Drawing.Imaging;

namespace ScreenOCRTranslator
{
    public partial class SelectionForm : Form
    {
        private Point startPoint;
        private Rectangle selectedRect;
        private Rectangle selectedRectScreen;    // 螢幕絕對座標（回傳用）
        private Bitmap backgroundScreenshot;
        private bool isDragging = false;
        private readonly MouseButtons activationButton;
        private MouseButtons draggingButton;
        public event Action<Bitmap, Rectangle> OnSelectionCompleted;

        // ✅ 改：回傳螢幕絕對座標
        public Rectangle SelectedRectangle => selectedRectScreen;

        public SelectionForm(MouseButtons activationButton = MouseButtons.Left) : this(activationButton, null, Rectangle.Empty) { }

        // 2026-10-08 Steve Peng：局部排除使用已存完整原圖，不再切回全螢幕遊戲擷取桌面。
        // 輸入保持 1:1 像素及座標；本表單擁有一份 Bitmap 副本，關閉時釋放，呼叫端原圖不受影響。
        internal SelectionForm(Bitmap image, Rectangle bounds) : this(MouseButtons.Left, image, bounds) { }

        private SelectionForm(MouseButtons activationButton, Bitmap image, Rectangle bounds)
        {
            this.activationButton = activationButton;
            this.DoubleBuffered = true;
            this.AutoScaleMode = AutoScaleMode.None;
            this.FormBorderStyle = FormBorderStyle.None;
            this.Opacity = 1;
            this.BackColor = Color.Gray;
            this.TopMost = true;
            this.Cursor = Cursors.Cross;
            this.ShowInTaskbar = false;
            this.KeyPreview = true;

            var screen = Screen.FromPoint(Cursor.Position);
            this.StartPosition = FormStartPosition.Manual;
            this.WindowState = FormWindowState.Normal;
            this.Bounds = image == null ? screen.Bounds : bounds;

            if (image != null)
            {
                if (image.Size != bounds.Size) throw new ArgumentException("原圖尺寸與框選座標不一致。");
                backgroundScreenshot = new Bitmap(image);
                return;
            }

            backgroundScreenshot = new Bitmap(this.Bounds.Width, this.Bounds.Height);
            using (Graphics g = Graphics.FromImage(backgroundScreenshot))
            {
                g.CopyFromScreen(this.Bounds.Location, Point.Empty, this.Bounds.Size);
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 原本全螢幕遊戲可能仍在前景，框選原圖留在其後；顯示後明確啟用此選取視窗。
            Activate(); BringToFront();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left || e.Button == activationButton)
            {
                isDragging = true;
                draggingButton = e.Button;
                startPoint = e.Location;
                selectedRect = Rectangle.Empty;
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (isDragging)
            {
                selectedRect = new Rectangle(
                    Math.Min(startPoint.X, e.X),
                    Math.Min(startPoint.Y, e.Y),
                    Math.Abs(startPoint.X - e.X),
                    Math.Abs(startPoint.Y - e.Y)
                );
                this.Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!isDragging || e.Button != draggingButton) return;
            isDragging = false;

            if (selectedRect.Width < 5 || selectedRect.Height < 5)
            {
                this.Close();
                return;
            }

            // ✅ 這個才是螢幕絕對座標（可為負值、可超過主螢幕寬度）
            var absoluteRect = new Rectangle(
                this.Bounds.Left + selectedRect.Left,
                this.Bounds.Top + selectedRect.Top,
                selectedRect.Width,
                selectedRect.Height
            );

            selectedRectScreen = absoluteRect;

            // 2026-09-30 Steve Peng: 使用框選前的原圖，避免把遮罩與選取框截進圖片。
            Rectangle crop = Rectangle.Intersect(selectedRect, new Rectangle(Point.Empty, backgroundScreenshot.Size));
            if (crop.Width < 5 || crop.Height < 5) { Close(); return; }
            selectedRectScreen = new Rectangle(Bounds.Left + crop.Left, Bounds.Top + crop.Top, crop.Width, crop.Height);
            Bitmap capture = backgroundScreenshot.Clone(crop, PixelFormat.Format24bppRgb);
            this.DialogResult = DialogResult.OK;
            this.Close();
            if (OnSelectionCompleted != null) OnSelectionCompleted(capture, selectedRectScreen);
            else capture.Dispose();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (backgroundScreenshot != null)
            {
                e.Graphics.DrawImageUnscaled(backgroundScreenshot, Point.Empty);
            }

            using (var dimBrush = new SolidBrush(Color.FromArgb(120, Color.Gray)))
            {
                e.Graphics.FillRectangle(dimBrush, this.ClientRectangle);
            }

            if (selectedRect != Rectangle.Empty)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var outerRect = Rectangle.Inflate(selectedRect, 3, 3);

                using (Pen outerPen = new Pen(Color.FromArgb(255, Color.LightBlue), 3f))
                {
                    e.Graphics.DrawRectangle(outerPen, outerRect);
                }

                using (Pen pen = new Pen(Color.FromArgb(255, Color.Red), 2.5f))
                {
                    e.Graphics.DrawRectangle(pen, selectedRect);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                backgroundScreenshot?.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
