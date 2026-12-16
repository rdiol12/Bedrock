using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace Bedrock
{
    // The agent's side of the console's live screen preview - the "thumbnail" the admin sees after clicking a PC.
    //
    // The rule this file exists to keep: no frame leaves the PC unless the red "being viewed" banner is on its screen.
    // BannerHost owns the banner on its own UI thread (so it works for the tray agent, the quiet no-tray agent and the
    // rescue PE alike). PreviewPump asks BannerHost to show the banner, checks that it really is showing, and only then
    // grabs and sends a frame - and checks again before every frame. If the banner cannot be shown (no desktop), the
    // preview is refused and the console is told why. The console has no switch for any of this.
    internal sealed class BannerHost
    {
        private Thread thread;
        private Control marshal;
        private FleetBanner banner;
        private readonly ManualResetEvent ready = new ManualResetEvent(false);
        private volatile bool started, failed, showing;
        private int holders;   // the VNC view and the preview each hold the banner; it goes away when neither does
        private readonly object gate = new object();

        // Test hook: the CI self-test runs without a visible session on some runners; it can swap in a fake banner
        // that records Show/Hide. Never set in the product.
        internal Func<bool> TestShow;
        internal Action TestHide;

        public bool Showing { get { return showing; } }

        private bool Start()
        {
            if (TestShow != null) return true;
            lock (gate)
            {
                if (started) return !failed;
                started = true;
                thread = new Thread(delegate()
                {
                    try
                    {
                        marshal = new Control();
                        marshal.CreateControl();
                        IntPtr h = marshal.Handle;   // force the handle so Invoke works
                        ready.Set();
                        Application.Run();
                    }
                    catch (Exception) { failed = true; ready.Set(); }
                });
                thread.IsBackground = true;
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            ready.WaitOne(5000);
            return !failed && marshal != null && marshal.IsHandleCreated;
        }

        // Puts the banner up (or keeps it up) for one more holder. True only when it is really on screen.
        public bool Acquire()
        {
            if (!Start()) return false;
            bool ok = false;
            try
            {
                if (TestShow != null) ok = TestShow();
                else
                    marshal.Invoke((MethodInvoker)delegate
                    {
                        if (banner == null || banner.IsDisposed) banner = new FleetBanner();
                        if (!banner.Visible) banner.Begin();
                        banner.TopMost = true;
                        ok = banner.Visible;
                    });
            }
            catch (Exception) { ok = false; }
            lock (gate) { if (ok) holders++; showing = ok || holders > 0; }
            return ok;
        }

        // Is the banner still up right now? Asked before every preview frame.
        public bool StillShowing()
        {
            if (TestShow != null) return showing;
            try
            {
                bool v = false;
                marshal.Invoke((MethodInvoker)delegate { v = banner != null && !banner.IsDisposed && banner.Visible; });
                showing = v;
                return v;
            }
            catch (Exception) { showing = false; return false; }
        }

        public void Release()
        {
            bool hide;
            lock (gate) { holders = Math.Max(0, holders - 1); hide = holders == 0; }
            if (!hide) return;
            showing = false;
            try
            {
                if (TestHide != null) { TestHide(); return; }
                if (marshal != null && marshal.IsHandleCreated)
                    marshal.Invoke((MethodInvoker)delegate { if (banner != null && !banner.IsDisposed) banner.Hide(); });
            }
            catch (Exception) { }
        }
    }

    // Sends preview frames while the console wants them and the banner is up. One small JPEG about every 1.5 s, scaled
    // to 640 px wide - enough for a thumbnail and a readable preview, light on a classroom network. Below-normal priority.
    internal sealed class PreviewPump
    {
        private readonly FleetSettings s;
        private readonly BannerHost banner;
        private readonly Action<string> log;
        private Thread thread;
        private volatile bool stop;
        public volatile bool Active;     // reported to the console as prev=1
        public volatile string Note = ""; // reported as prevnote= when a preview could not start

        public const int FrameWidth = 640;
        public int IntervalMs = 1500;

        // Test hook: a fixed frame instead of a real screen grab (CI runners have no useful screen to grab).
        internal Func<byte[]> TestGrab;

        public PreviewPump(FleetSettings settings, BannerHost host, Action<string> logger)
        {
            s = settings; banner = host; log = logger ?? delegate { };
        }

        public bool Running { get { return thread != null && thread.IsAlive; } }

        public void Want(bool on)
        {
            if (on && !Running) { stop = false; thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal }; thread.Start(); }
            else if (!on) stop = true;
        }

        private void Loop()
        {
            if (!banner.Acquire())
            {
                Note = "No preview: this PC has no desktop to show the 'being viewed' banner on, so it sends nothing.";
                log("Preview refused: the banner could not be shown.");
                Active = false;
                return;
            }
            Note = "";
            Active = true;
            log("Screen preview started (banner is showing).");
            int fails = 0;
            try
            {
                while (!stop)
                {
                    if (!banner.StillShowing()) { log("Preview stopped: the banner is no longer on screen."); break; }
                    byte[] jpg = TestGrab != null ? TestGrab() : Grab(FrameWidth);
                    if (jpg == null) { fails++; if (fails > 5) break; Thread.Sleep(IntervalMs); continue; }
                    string reply = Send(jpg);
                    if (reply == null) { if (++fails > 5) break; }
                    else
                    {
                        fails = 0;
                        if (reply.Trim() != "PREVIEW=1") break;   // the console closed the preview
                    }
                    Thread.Sleep(IntervalMs);
                }
            }
            finally
            {
                Active = false;
                banner.Release();
                log("Screen preview stopped.");
            }
        }

        private string Send(byte[] jpg)
        {
            try
            {
                string url = s.ServerUrl.TrimEnd('/') + "/api/shot?token=" + Fleet.Enc(s.Token) + "&id=" + Fleet.Enc(s.PcId) + "&banner=1";
                HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
                r.Method = "POST";
                r.ContentType = "image/jpeg";
                r.Timeout = 15000;
                r.ContentLength = jpg.Length;
                using (Stream o = r.GetRequestStream()) o.Write(jpg, 0, jpg.Length);
                using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
                using (StreamReader rd = new StreamReader(resp.GetResponseStream())) return rd.ReadToEnd();
            }
            catch (Exception) { return null; }
        }

        // The whole desktop (all monitors), scaled to width px, as a JPEG.
        internal static byte[] Grab(int width)
        {
            try
            {
                Rectangle v = SystemInformation.VirtualScreen;
                if (v.Width <= 0 || v.Height <= 0) return null;
                using (Bitmap full = new Bitmap(v.Width, v.Height, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(full)) g.CopyFromScreen(v.Left, v.Top, 0, 0, v.Size, CopyPixelOperation.SourceCopy);
                    return Jpeg(full, width, 60L);
                }
            }
            catch (Exception) { return null; }
        }

        internal static byte[] Jpeg(Image src, int width, long quality)
        {
            int w = Math.Min(width, src.Width), h = Math.Max(1, (int)Math.Round(src.Height * (double)w / src.Width));
            using (Bitmap small = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(src, 0, 0, w, h);
                }
                ImageCodecInfo codec = null;
                foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders()) if (c.MimeType == "image/jpeg") codec = c;
                using (MemoryStream ms = new MemoryStream())
                {
                    if (codec == null) small.Save(ms, ImageFormat.Jpeg);
                    else
                    {
                        EncoderParameters ps = new EncoderParameters(1);
                        ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                        small.Save(ms, codec, ps);
                    }
                    return ms.ToArray();
                }
            }
        }
    }
}
