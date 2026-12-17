// Adapted from Stackshot tests/app/AppTestsScroll.cs (MIT), Copyright (c) 2026 Rubén Martínez (@rubenitx).
// Pinned source: 57d2e2cd86e332ab309b88925293f43575082d60
// Scrolling capture, suite "scroll": the Stitcher alone, fed with frames cut from a synthetic page (lines of random
// "text" on white). Whole-pixel and fractional scrolls (what 125 % and 150 % produce), scrolling up, jumps too long to
// follow, repeating content and a floating button that stays put while the page moves. No screen is read.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using VuSnap.Core;
using VuSnap.Models;
using VuSnap.Services;

namespace VuSnap.Tests
{
    static class AppTestsScroll
    {
        const string SuiteName = "scroll";
        const int W = 320, H = 320, PageH = 1800, IgnoreRight = 24;

        static void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }

        public static void Suite(Action<string,Action> run)
        {
            run("whole-pixel scrolls stitch exactly", WholePixels);
            run("fractional scrolls still stitch", Fractional);
            run("scrolling up is told and stitching resumes", Up);
            run("a jump past the screen is lost, not guessed", Jump);
            run("repeating content is never guessed by the tolerant match", Repeating);
            run("a floating button is not repeated down the image", Floating);
            run("scroll validates bounds, duplicates and cancellation", Limits);
            run("four repeated rows across a gap cannot join two pages", ShortFalseOverlap);
            run("auto scroll awaits fresh frames and pauses on starvation", WheelFeedback);
            run("Finish drains the last verified manual and Auto frame after the controller takes focus", FinishDrain);
            run("Finish respects foreign focus, stale wheel frames and the session timeout", FinishGuards);
            run("GPU crop preserves pixels, row pitch and bounds", GpuCropTest.Run);
            run("scroll preserves fixed header and footer", FixedEdges);
            run("scroll crop and mixed-DPI pointer guards", Geometry);
        }

        static void ShortFalseOverlap()
        {
            // Two disjoint views with the same four-row motif at opposite edges.
            var random = new Random(19041);
            var first = new int[W * H];
            var jumped = new int[W * H];
            for (int i = 0; i < first.Length; i++)
            {
                first[i] = random.Next(0x1000000);
                jumped[i] = random.Next(0x1000000);
            }
            Array.Copy(first, (H - 4) * W, jumped, 0, 4 * W);
            var stitcher = New();
            Feed(stitcher, first);
            Check(Feed(stitcher, jumped) == Stitcher.Result.Lost, "tiny overlap accepted");
            Check(stitcher.Height == H, "unverified rows were published");

            var valid = new int[W * H];
            Array.Copy(first, W * 80, valid, 0, W * (H - 80));
            Check(Feed(stitcher, valid) == Stitcher.Result.Added, "valid reference lost");
        }

        static void WheelFeedback()
        {
            var feedback = new ScrollWheelFeedback();
            var sent = TimeSpan.FromSeconds(10);
            feedback.Sent(sent);
            feedback.Observe(sent - TimeSpan.FromMilliseconds(1), 0);
            Check(feedback.Pending && feedback.UnchangedSteps == 0, "stale frame counted");
            Check(!feedback.TimedOut(sent.Add(TimeSpan.FromSeconds(1))), "premature timeout");
            Check(feedback.TimedOut(sent.Add(TimeSpan.FromSeconds(6))) && feedback.Pending, "missing frame acknowledged");
            feedback.Reset();
            for (int i = 1; i <= 4; i++)
            {
                feedback.Sent(sent);
                feedback.Observe(sent + TimeSpan.FromMilliseconds(300), 0);
                feedback.Observe(sent + TimeSpan.FromMilliseconds(400), 0);
                Check(!feedback.Pending && feedback.UnchangedSteps == i, "expected one observation per wheel");
                sent += TimeSpan.FromSeconds(1);
            }
            feedback.Sent(sent);
            feedback.Observe(sent + TimeSpan.FromMilliseconds(300), 20);
            Check(feedback.UnchangedSteps == 0 && !feedback.Pending, "growth must clear idle count");
        }

        static void FinishDrain()
        {
            var page = Page(false);
            foreach (var auto in new[] { false, true })
            {
                var control = new ScrollCaptureControl { ControlWindow = 2, Auto = auto };
                var gate = new ScrollFrameGate(1, control.ControlWindow);
                var stitcher = New();
                gate.Next(0, 1, auto, false);
                Check(gate.Next(250, 1, auto, false) == ScrollFrameGate.Step.Capture, "source ready");
                Feed(stitcher, Frame(page, 0));
                if (auto) gate.WheelSent(250, TimeSpan.FromSeconds(10));

                // Mouse-down changes foreground before Click requests Finish.
                Check(gate.Next(260, 2, auto, false) == ScrollFrameGate.Step.Waiting, "ordinary capture must pause");
                Check(!gate.CanAppend(2, ScrollFrameGate.Step.Capture), "controller allowed regular capture");
                control.Finish();
                Check(!control.Auto && control.FinishRequested, "Finish must stop Auto");
                var due = auto ? 950 : 550;
                Check(gate.Next(300, 2, control.Auto, control.FinishRequested) == ScrollFrameGate.Step.Settling, "no drain");
                Check(gate.Next(due - 1, 2, false, true) == ScrollFrameGate.Step.Settling, "early final read");
                var step = gate.Next(due, 2, false, true);
                Check(step == ScrollFrameGate.Step.Last && gate.CanAppend(2, step), "deadline shifted");
                Check(gate.Wheel.Pending == auto && gate.Wheel.Accepts(TimeSpan.FromSeconds(11)), "lost wheel feedback");
                Check(Feed(stitcher, Frame(page, 57)) == Stitcher.Result.Added && stitcher.Height == H + 57, "missing tail");
                Check(Feed(stitcher, Frame(page, 57)) == Stitcher.Result.Same && stitcher.Height == H + 57, "duplicate tail");
            }
        }

        static void FinishGuards()
        {
            var gate = new ScrollFrameGate(1, 2);
            gate.Next(0, 1, true, false);
            gate.WheelSent(250, TimeSpan.FromSeconds(10));
            gate.Next(300, 2, false, true);
            var last = gate.Next(950, 2, false, true);
            Check(!gate.Wheel.Accepts(TimeSpan.FromSeconds(10)), "stale pre-wheel frame");
            Check(!gate.CanAppend(3, last), "foreign focus during readback");

            gate = new ScrollFrameGate(1, 2);
            gate.Next(0, 1, false, false);
            gate.Next(300, 3, false, false);
            Check(gate.Next(310, 2, false, true) == ScrollFrameGate.Step.Unverified, "resume from unrelated window");
            gate.Next(179_800, 1, false, false);
            gate.Next(179_900, 2, false, true);
            Check(gate.Next(180_000, 2, false, true) == ScrollFrameGate.Step.Timeout, "Finish extended session");
        }

        static void Geometry()
        {
            var crop=new Rectangle(50,100,800,600);
            ScrollCaptureGeometry.ValidateCrop(1000,800,crop);
            try { ScrollCaptureGeometry.ValidateCrop(1000,800,new Rectangle(500,100,800,600)); throw new Exception("Expected crop bounds failure"); }
            catch(CaptureException ex){ Check(ex.Code=="ERR_SCROLL_001","crop code"); }
            try { ScrollCaptureGeometry.ValidateSource(8192,8192); throw new Exception("Expected source limit"); }
            catch(CaptureException ex){ Check(ex.Code=="ERR_SCROLL_005","source code"); }
            var bounds=new Rectangle(-1500,200,1500,1200);
            Check(ScrollCaptureGeometry.IsPointerInCrop(bounds,crop,1000,800,new Point(-1425,350)),"negative-origin scaled top-left");
            Check(!ScrollCaptureGeometry.IsPointerInCrop(bounds,crop,1000,800,new Point(-1426,350)),"outside crop");
            Check(!ScrollCaptureGeometry.IsPointerInCrop(bounds,crop,1000,800,new Point(0,350)),"outside window");
            Check(SettingsService.Validate(new AppSettings{ DefaultCaptureMode="Scrolling" }),"scroll mode persists");
        }

        static void Limits()
        {
            try { new Stitcher(0, 320, 0, 1000); throw new Exception("Expected bounds rejection"); }
            catch (CaptureException ex) { Check(ex.Code == "ERR_SCROLL_001", "bounds code"); }
            var page = Page(false);
            var s = new Stitcher(W, H, IgnoreRight, H+20);
            Check(Feed(s, Frame(page, 0)) == Stitcher.Result.First, "first");
            Check(Feed(s, Frame(page, 0)) == Stitcher.Result.Same, "duplicate");
            Check(Feed(s, Frame(page, 37)) == Stitcher.Result.Full && s.Height==H, "limit must not truncate a frame");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try { s.Add(Frame(page, 5), out _, out _, cancel.Token); throw new Exception("Expected cancellation"); }
            catch (OperationCanceledException) { }
        }

        static void FixedEdges()
        {
            var page = Page(false);
            const int top=24, bottom=20, delta=40;
            int[] Fixed(int offset)
            {
                var frame=Frame(page,offset);
                for(int y=0;y<top;y++) for(int x=0;x<W;x++) frame[y*W+x]=0x335577;
                for(int y=H-bottom;y<H;y++) for(int x=0;x<W;x++) frame[y*W+x]=0x992244;
                return frame;
            }
            var s=New();
            Check(Feed(s,Fixed(0))==Stitcher.Result.First,"first");
            Check(Feed(s,Fixed(delta))==Stitcher.Result.Added,"shift with fixed edges");
            Check(s.Height==H+delta,"fixed edges height");
            using var bitmap=s.Compose();
            var pixels=Pixels(bitmap);
            for(int y=0;y<top;y++) Check((pixels[y*W]&0xFFFFFF)==0x335577,"header");
            for(int y=H+delta-bottom;y<H+delta;y++) Check((pixels[y*W]&0xFFFFFF)==0x992244,"footer");
            for(int y=top;y<H+delta-bottom;y++)
                Check((pixels[y*W+13]&0xFFFFFF)==(page[y*W+13]&0xFFFFFF),"body "+y);
        }

        // Lines of 11 rows every 18, each row its own random pattern of dark "letters".
        static int[] Page(bool repeating)
        {
            int[] p = new int[W * PageH];
            for (int i = 0; i < p.Length; i++) p[i] = 0xFFFFFF;
            Random line = new Random(7);
            for (int top = 6; top + 11 < PageH; top += 18)
            {
                Random rnd = repeating ? new Random(11) : new Random(line.Next());
                for (int y = top; y < top + 11; y++)
                {
                    int x = 8 + rnd.Next(6);
                    while (x < W - 40)
                    {
                        int len = 2 + rnd.Next(5), gap = 1 + rnd.Next(4);
                        int shade = 0x20 + rnd.Next(0x50);
                        for (int k = 0; k < len && x + k < W - 40; k++) p[y * W + x + k] = (shade << 16) | (shade << 8) | shade;
                        x += len + gap;
                    }
                }
            }
            return p;
        }

        // The area as it shows the page scrolled to `at` rows, blending two rows when `at` is fractional.
        static int[] Frame(int[] page, double at)
        {
            int[] f = new int[W * H];
            int a = (int)Math.Floor(at);
            double t = at - a;
            for (int y = 0; y < H; y++)
            {
                int r0 = (a + y) * W, r1 = Math.Min(PageH - 1, a + y + 1) * W;
                for (int x = 0; x < W; x++)
                {
                    int p0 = page[r0 + x], p1 = page[r1 + x];
                    if (t == 0) { f[y * W + x] = p0; continue; }
                    int c = 0;
                    for (int s = 0; s < 24; s += 8)
                    {
                        int v = (int)Math.Round(((p0 >> s) & 255) * (1 - t) + ((p1 >> s) & 255) * t);
                        c |= v << s;
                    }
                    f[y * W + x] = c;
                }
            }
            return f;
        }

        static Stitcher New() { return new Stitcher(W, H, IgnoreRight, 30000); }

        static Stitcher.Result Feed(Stitcher s, int[] frame)
        {
            Stitcher.Result r;
            int added;
            s.Add(frame, out r, out added);
            return r;
        }

        static int[] Pixels(Bitmap b)
        {
            int[] px = new int[b.Width * b.Height];
            BitmapData bd = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { for (int y = 0; y < b.Height; y++) Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), px, y * b.Width, b.Width); }
            finally { b.UnlockBits(bd); }
            return px;
        }

        // Pixels of the stitched image that differ from the page, in rows [0, rows) and columns [x0, x1).
        static int Differences(int[] stitched, int[] page, int rows, int x0, int x1)
        {
            int n = 0;
            for (int y = 0; y < rows; y++)
                for (int x = x0; x < x1; x++)
                    if ((stitched[y * W + x] & 0xFFFFFF) != (page[y * W + x] & 0xFFFFFF)) n++;
            return n;
        }

        static void WholePixels()
        {
            int[] page = Page(false);
            Stitcher s = New();
            int[] at = { 0, 37, 90, 160, 230, 300, 380 };
            for (int i = 0; i < at.Length; i++)
            {
                Stitcher.Result r = Feed(s, Frame(page, at[i]));
                Check(r == (i == 0 ? Stitcher.Result.First : Stitcher.Result.Added), "frame at " + at[i] + ": " + r);
            }
            Check(s.Height == H + 380, "height " + s.Height);
            using (Bitmap b = s.Compose())
                Check(Differences(Pixels(b), page, H + 380, 0, W) == 0, "the stitched image is the page");
        }

        static void Fractional()
        {
            int[] page = Page(false);
            Stitcher s = New();
            double[] at = { 0, 40.4, 81.2, 120.6, 161.0, 201.4, 242.2 };
            for (int i = 0; i < at.Length; i++)
            {
                Stitcher.Result r = Feed(s, Frame(page, at[i]));
                Check(r != Stitcher.Result.Lost && r != Stitcher.Result.Up, "frame at " + at[i] + ": " + r);
            }
            int want = H + 242;
            Check(Math.Abs(s.Height - want) <= at.Length, "height " + s.Height + ", about " + want);

            // A steady fractional scroll (4.2 rows a frame, as smooth scrolling at 125 % gives) keeps its length: the
            // fraction left over is carried instead of lost on every frame.
            Stitcher t = New();
            for (int i = 0; i <= 60; i++) Feed(t, Frame(page, i * 4.2));
            int steady = H + (int)Math.Round(60 * 4.2);
            Check(Math.Abs(t.Height - steady) <= 2, "steady 4.2-row scroll: height " + t.Height + ", should be about " + steady);
        }

        static void Up()
        {
            int[] page = Page(false);
            Stitcher s = New();
            Check(Feed(s, Frame(page, 0)) == Stitcher.Result.First, "first");
            Check(Feed(s, Frame(page, 60)) == Stitcher.Result.Added, "down 60");
            Stitcher.Result up = Feed(s, Frame(page, 30));
            Check(up == Stitcher.Result.Up, "up 30: " + up);
            Check(s.Height == H + 60, "nothing added going up: " + s.Height);
            Check(Feed(s, Frame(page, 90)) == Stitcher.Result.Added, "down again to 90");
            Check(s.Height == H + 90, "height " + s.Height);
            using (Bitmap b = s.Compose())
                Check(Differences(Pixels(b), page, H + 90, 0, W) == 0, "the stitched image is the page");
        }

        static void Jump()
        {
            int[] page = Page(false);
            Stitcher s = New();
            Feed(s, Frame(page, 0));
            Stitcher.Result r = Feed(s, Frame(page, H + 50));
            Check(r == Stitcher.Result.Lost, "no overlap: " + r);
            Check(s.Height == H, "nothing added: " + s.Height);
        }

        static void Repeating()
        {
            int[] page = Page(true);
            Stitcher s = New();
            Feed(s, Frame(page, 0));
            Stitcher.Result r = Feed(s, Frame(page, 40.5));
            Check(r != Stitcher.Result.Added, "a shift was guessed in repeating lines: " + r + ", height " + s.Height);
        }

        // A 16 x 16 textured square that stays at the same place on screen, over the text, not aligned to the cells.
        static void Stamp(int[] frame)
        {
            for (int y = 271; y < 287; y++)
                for (int x = 237; x < 253; x++)
                    frame[y * W + x] = ((x / 3 + y / 3) & 1) == 0 ? 0x3060C0 : 0xF0A030;
        }

        static void Floating()
        {
            int[] page = Page(false);
            Stitcher s = New();
            int last = 0;
            for (int at = 0; at <= 640; at += 40)
            {
                int[] f = Frame(page, at);
                Stamp(f);
                Stitcher.Result r = Feed(s, f);
                Check(r == (at == 0 ? Stitcher.Result.First : Stitcher.Result.Added), "frame at " + at + ": " + r);
                last = at;
            }
            Check(s.Height == H + last, "height " + s.Height);
            using (Bitmap b = s.Compose())
            {
                // Above the last screen the button would show 16 times without the fix; at most a sliver may remain.
                int diff = Differences(Pixels(b), page, last, 232, 256);
                Check(diff < 16 * 16, "pixels of the button left above the last screen: " + diff);
            }
        }
    }
}
