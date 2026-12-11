using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class Program
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static object Call(object target, string name, params object[] arguments) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(target, arguments)!;

    private static BitmapSource Solid(byte red, byte green, byte blue)
    {
        var pixels = new byte[] { blue, green, red, 255 };
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Pixel(TaskbarPreviewService preview)
    {
        var bitmap = (BitmapSource)Call(preview, "RenderCover", 250, 160);
        Check(bitmap.PixelWidth == 160 && bitmap.PixelHeight == 160, "thumbnail exceeded requested dimensions");
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(80, 80, 1, 1), pixel, 4, 0);
        return pixel;
    }

    private static void SettleGraphics()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    [STAThread]
    public static int Main()
    {
        Trace.Listeners.Add(new ConsoleTraceListener());
        var app = new Application();
        foreach (string name in new[] { "Prev", "Play", "Pause", "Next" })
            app.Resources["Icon" + name + "Geometry"] = Geometry.Parse("M 4,4 L 20,12 L 4,20 Z");
        var window = new Window { Title = "PureTune taskbar checks", Width = 360, Height = 360 };
        int previous = 0, playPause = 0, next = 0;
        using var preview = new TaskbarPreviewService(window, () => previous++, () => playPause++, () => next++);
        try
        {
            var info = window.TaskbarItemInfo;
            Check(info.ThumbButtonInfos.Count == 3 && info.ThumbButtonInfos.All(b => !b.IsEnabled), "empty player must disable controls");
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
            var hwnd = new WindowInteropHelper(window).Handle;
            bool enabled = (bool)typeof(TaskbarPreviewService).GetField("_customPreviewEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(preview)!;
            Check(enabled, "DWM rejected iconic bitmap attributes");

            var first = new TrackItem { Id = 1, Name = "First", Artists = "Fixture" };
            var second = new TrackItem { Id = 2, Name = "Second", Artists = "Fixture" };
            preview.SetTrack(first);
            preview.SetArtwork(first, Solid(255, 0, 0));
            Check(Pixel(preview)[2] == 255, "first artwork missing");
            preview.SetTrack(second);
            Check(Pixel(preview)[2] != 255, "previous artwork leaked across track change");
            preview.SetArtwork(first, Solid(255, 0, 0));
            Check(Pixel(preview)[2] != 255, "stale artwork callback was accepted");
            preview.SetArtwork(second, Solid(0, 0, 255));
            Check(Pixel(preview)[0] == 255 && info.Description.Contains("Second"), "current artwork/description mismatch");
            Console.WriteLine("PASS artwork switching, stale completion, tooltip and thumbnail dimensions");

            preview.SetPlaying(true);
            Check(info.ThumbButtonInfos[1].Description == "暂停", "playing state mismatch");
            var pauseIcon = info.ThumbButtonInfos[1].ImageSource;
            preview.SetPlaying(false);
            Check(info.ThumbButtonInfos[1].Description == "播放" && !ReferenceEquals(pauseIcon, info.ThumbButtonInfos[1].ImageSource), "paused state mismatch");
            foreach (var button in info.ThumbButtonInfos)
            {
                Check(button.IsEnabled && !button.DismissWhenClicked, "toolbar must remain open after clicking");
                Call(button, "InvokeClick");
            }
            Check(previous == 1 && playPause == 1 && next == 1, "toolbar action routed to wrong callback");
            Console.WriteLine("PASS previous/play-pause/next callbacks and state icons");

            // 没有真正展开任务栏预览时，DWM 的默认请求上限小于 128px。
            // 生产消息路径使用 DWM lParam 中的上限，主动提交检查使用 64px。
            Check((bool)Call(preview, "SubmitBitmap", hwnd, 64, 64, false), "DWM rejected thumbnail");
            Check((bool)Call(preview, "SubmitBitmap", hwnd, 200, 200, true), "DWM rejected live preview");
            window.WindowState = WindowState.Minimized;
            preview.SetArtwork(second, Solid(0, 255, 0));
            Check(Pixel(preview)[1] == 255, "minimized artwork update lost");
            Check((bool)Call(preview, "SubmitBitmap", hwnd, 64, 64, false), "minimized DWM submission failed");
            SendMessage(hwnd, 0x0323, IntPtr.Zero, (IntPtr)((64 << 16) | 64));
            Console.WriteLine("PASS native DWM thumbnail/live preview and minimized refresh");

            SettleGraphics();
            uint before = GetGuiResources(Process.GetCurrentProcess().Handle, 0);
            for (int i = 0; i < 100; i++)
                Check((bool)Call(preview, "SubmitBitmap", hwnd, 64, 64, false), "repeated DWM submission failed");
            SettleGraphics();
            uint after = GetGuiResources(Process.GetCurrentProcess().Handle, 0);
            Check(after <= before + 2, $"GDI resources leaked: {before} -> {after}");
            preview.Dispose();
            preview.Dispose();
            Check(window.TaskbarItemInfo == null, "taskbar state not released");
            Check(!(bool)typeof(TaskbarPreviewService).GetField("_customPreviewEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(preview)!, "custom preview not disabled");
            Console.WriteLine($"PASS GDI lifetime ({before} -> {after}), native teardown and idempotent disposal");
            Console.WriteLine("4 taskbar checks passed on Windows; no music service or account used.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            window.Close();
            app.Shutdown();
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);
}
