using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace CircuitSuperExpand.StandaloneRuntime
{
    internal sealed class LoadingIndicatorWindow : IDisposable
    {
        private const int RenderIntervalMs = 33;
        private const double StallSeconds = .12;
        private readonly object gate = new object();
        private readonly int[][] frames;
        private readonly int frameSize;
        private Frame current;
        private bool disposed;
        private string error;

        internal LoadingIndicatorWindow(int[][] frames, int frameSize)
        {
            this.frames = frames;
            this.frameSize = frameSize;
            new Thread(Run) { IsBackground = true, Name = "Loading animation" }.Start();
        }

        internal string Error => Volatile.Read(ref error);

        internal sealed class Frame
        {
            internal readonly IntPtr GameWindow;
            internal readonly float Left, Top, Width, Height;
            internal readonly long PresentedAt;
            internal readonly double Phase, CyclesPerSecond;

            internal Frame(IntPtr gameWindow, float left, float top, float width, float height, long presentedAt,
                double phase, double cyclesPerSecond)
            {
                GameWindow = gameWindow;
                Left = left;
                Top = top;
                Width = width;
                Height = height;
                PresentedAt = presentedAt;
                Phase = phase;
                CyclesPerSecond = cyclesPerSecond;
            }

            internal int Index(double elapsed, int count)
            {
                double phase = Phase + elapsed * CyclesPerSecond;
                return (int)((phase - Math.Floor(phase)) * count);
            }
        }

        internal void Observe(Frame frame)
        {
            lock (gate)
            {
                if (disposed) return;
                current = frame;
                Monitor.Pulse(gate);
            }
        }

        internal void Clear() => Observe(null);

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                current = null;
                Monitor.Pulse(gate);
            }
        }

        private void Run()
        {
            try
            {
                while (true)
                {
                    Frame first;
                    lock (gate)
                    {
                        while (!disposed && current == null) Monitor.Wait(gate);
                        if (disposed) return;
                        first = current;
                    }
                    Animate(first.GameWindow);
                }
            }
            catch (Exception failure)
            {
                lock (gate) disposed = true;
                Volatile.Write(ref error, failure.Message);
            }
        }

        private void Animate(IntPtr gameWindow)
        {
            using (var surface = new Surface())
            {
                while (true)
                {
                    while (PeekMessage(out var message, IntPtr.Zero, 0, 0, 1))
                        DispatchMessage(ref message);

                    Frame frame;
                    lock (gate) frame = current;
                    if (frame == null || frame.GameWindow != gameWindow) return;
                    double elapsed = (Stopwatch.GetTimestamp() - frame.PresentedAt) / (double)Stopwatch.Frequency;
                    if (elapsed >= StallSeconds && TryPosition(frame, out var position, out var size))
                        surface.Draw(position, size, frames[frame.Index(elapsed, frames.Length)], frameSize);
                    else surface.Hide();
                    Thread.Sleep(RenderIntervalMs);
                }
            }
        }

        private static bool TryPosition(Frame frame, out Point position, out Size size)
        {
            position = default;
            size = default;
            var gameWindow = frame.GameWindow;
            if (GetForegroundWindow() != gameWindow || IsIconic(gameWindow)
                || !GetClientRect(gameWindow, out var client) || !ClientToScreen(gameWindow, out position)) return false;
            int x = (int)Math.Round(frame.Left * client.Right), y = (int)Math.Round(frame.Top * client.Bottom);
            size = new Size((int)Math.Round(frame.Width * client.Right), (int)Math.Round(frame.Height * client.Bottom));
            if (x < 0 || y < 0 || size.Width <= 0 || size.Height <= 0
                || x + size.Width > client.Right || y + size.Height > client.Bottom) return false;
            position.X += x;
            position.Y += y;
            return true;
        }

        private sealed class Surface : IDisposable
        {
            private readonly IntPtr window, dc;
            private IntPtr bitmap, previousBitmap;
            private Size bitmapSize;
            private bool visible;

            internal Surface()
            {
                const uint noActivate = 0x08000000, layered = 0x80000, toolWindow = 0x80,
                    transparent = 0x20, topmost = 0x08, popup = 0x80000000;
                // Owning this window from Unity would attach the input queues
                // and let a blocked game window stall the animation thread too.
                window = CreateWindowEx(noActivate | layered | toolWindow | transparent | topmost, "STATIC", null, popup,
                    0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (window == IntPtr.Zero) throw new Win32Exception();
                dc = CreateCompatibleDC(IntPtr.Zero);
                if (dc == IntPtr.Zero)
                {
                    var failure = new Win32Exception();
                    DestroyWindow(window);
                    throw failure;
                }
            }

            internal void Draw(Point position, Size size, int[] pixels, int sourceSize)
            {
                if (bitmapSize.Width != size.Width || bitmapSize.Height != size.Height)
                {
                    FreeBitmap();
                    var buffer = new BitmapInfo(size.Width, size.Height);
                    bitmap = CreateDIBSection(dc, ref buffer, 0, out _, IntPtr.Zero, 0);
                    if (bitmap == IntPtr.Zero) throw new Win32Exception();
                    previousBitmap = SelectObject(dc, bitmap);
                    if (previousBitmap == IntPtr.Zero || previousBitmap == new IntPtr(-1)) throw new Win32Exception();
                    bitmapSize = size;
                }
                var info = new BitmapInfo(sourceSize, sourceSize);
                var source = new Point();
                const uint sourceCopy = 0x00cc0020, opaque = 4;
                if (StretchDIBits(dc, 0, 0, size.Width, size.Height, 0, 0, sourceSize, sourceSize, pixels, ref info, 0, sourceCopy) <= 0
                    || !UpdateLayeredWindow(window, IntPtr.Zero, ref position, ref size, dc, ref source, 0, IntPtr.Zero, opaque))
                    throw new Win32Exception();
                if (!visible) ShowWindow(window, 8); // SW_SHOWNA
                visible = true;
            }

            internal void Hide()
            {
                if (visible) ShowWindow(window, 0);
                visible = false;
            }

            private void FreeBitmap()
            {
                if (bitmap == IntPtr.Zero) return;
                if (previousBitmap != IntPtr.Zero && previousBitmap != new IntPtr(-1)) SelectObject(dc, previousBitmap);
                DeleteObject(bitmap);
                bitmap = IntPtr.Zero;
                previousBitmap = IntPtr.Zero;
            }

            public void Dispose()
            {
                DestroyWindow(window);
                FreeBitmap();
                DeleteDC(dc);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point { internal int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Size
        {
            internal int Width, Height;
            internal Size(int width, int height) { Width = width; Height = height; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { internal int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            private uint headerSize;
            private int width, height;
            private ushort planes, bitCount;
            private uint compression, sizeImage;
            private int horizontalDensity, verticalDensity;
            private uint colorsUsed, importantColors;

            internal BitmapInfo(int width, int height) : this()
            {
                headerSize = 40;
                this.width = width;
                this.height = -height; // Top-down RGB rows.
                planes = 1;
                bitCount = 32;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Message
        {
            private IntPtr window;
            private uint message;
            private UIntPtr wParam;
            private IntPtr lParam;
            private uint time;
            private Point point;
            private uint privateData;
        }

        [DllImport("user32.dll")] internal static extern IntPtr GetActiveWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, out Point point);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string className, string name, uint style, int x, int y,
            int width, int height, IntPtr owner, IntPtr menu, IntPtr instance, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint mode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DispatchMessage(ref Message message);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr destination, ref Point position, ref Size size,
            IntPtr source, ref Point sourcePosition, uint colorKey, IntPtr blend, uint flags);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int StretchDIBits(IntPtr dc, int x, int y, int width, int height,
            int sourceX, int sourceY, int sourceWidth, int sourceHeight, int[] bits, ref BitmapInfo info, uint usage, uint operation);
    }
}
