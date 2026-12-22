using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static class GrantChecks
{
    static int count;
    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new Exception(message);
        count++;
        Console.WriteLine("PASS " + message);
    }
    static void Click(PanelUI ui, string name)
    {
        ui.Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    static PanelUI Create(bool mcp, string dir, Target target)
    {
        var panel = new PanelUI(mcp, new LocalStore(dir), true, () => new List<Target> { target });
        var w = panel.W;
        w.ShowInTaskbar = false;
        w.ShowActivated = false;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -15000;
        w.Top = -10000;
        return panel;
    }
    static void SimulateLateClick(PanelUI panel, Target target)
    {
        var picker = panel.Get<ComboBox>("Picker");
        picker.ItemsSource = new[] { target };
        picker.SelectedItem = target;
        Click(panel, "Run");
        Check(panel.Shared == null && !panel.Get<Button>("Run").IsEnabled, "A stale button cannot grant a window");
    }
    static async Task<Session> Grant(PanelUI panel, Target target)
    {
        var t = panel.Request(CancellationToken.None, 4000);
        for (int k = 0; k < 80 && !panel.Get<Button>("Run").IsEnabled; k++)
            await Task.Delay(25);
        Check(panel.Get<Button>("Run").IsEnabled && !t.IsCompleted, "A pending request enables the grant");
        Check(panel.Get<ComboBox>("Picker").SelectedItem == target && panel.Shared == null, "The local suggestion must not automatically grant access");
        Check(!panel.Get<StackPanel>("Access").IsVisible && !panel.Get<CheckBox>("Picture").IsVisible, "No permission configuration is required");
        Click(panel, "Run");
        var session = await t;
        Check(session != null && session.IsValid() && panel.Shared == session, "The granted window belongs to this request");
        Check(session.Picture && session.Points && session.Ocr && session.Policy == InputPolicy.Automatic, "Approved share allows on-demand reads with foreground actions separately reviewed");
        return session;
    }
    static async Task Run(string dir)
    {
        using (var fixture = Demo.Spawn())
        {
            PanelUI remote = null, local = null;
            try
            {
                var target = await Task.Run(() => Demo.Wait(fixture, CancellationToken.None));
                remote = Create(true, dir, target);
                SimulateLateClick(remote, target);
                await remote.Request(CancellationToken.None, 120);
                SimulateLateClick(remote, target);
                using (var source = new CancellationTokenSource())
                {
                    var request = remote.Request(source.Token);
                    source.Cancel();
                    try
                    {
                        await request;
                    }
                    catch (OperationCanceledException) { }
                    Check(request.IsCanceled, "Grant cancellation propagated");
                    SimulateLateClick(remote, target);
                }
                var granted = await Grant(remote, target);
                var first = await granted.Read(false, false, granted.Token);
                var review = remote.Confirm(granted, new Review { Title = "Test", Message = "Review", Warning = "" }, granted.Token);
                Click(remote, "Decline");
                Check(!await review && remote.Shared == granted && remote.Get<TextBlock>("State").Text.Contains("仍在共享"), "Denying one request keeps the grant and updates status");
                remote.Stop("stop");
                Check(!granted.Active && granted.Last == null && remote.Shared == null, "Stop invalidates all observations");
                SimulateLateClick(remote, target);
                granted = await Grant(remote, target);
                local = Create(false, dir, target);
                local.Get<CheckBox>("Picture").IsChecked = true;
                local.Get<CheckBox>("Ocr").IsChecked = true;
                var img = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
                img.Freeze();
                local.Report(new Frame { View = new View { image = img, target = target }, Text = new[] { new OcrLine { text = "OCR test row", width = 1, height = 1 } } }, "Local");
                local.Get<RadioButton>("OcrTab").IsChecked = true;
                Check(local.Get<ListBox>("Controls").Items.Count == 1, "OCR rows appear when enabled");
                local.Get<CheckBox>("Ocr").IsChecked = false;
                Check(!local.Get<RadioButton>("OcrTab").IsEnabled && local.Get<ListBox>("Controls").Items.Count == 0 &&
                    local.Get<Image>("Preview").Source == img, "Disabling OCR clears only text");
                local.Get<CheckBox>("Picture").IsChecked = false;
                Check(local.Get<Image>("Preview").Source == null, "Disabling an image clears the preview");
                Demo.Close(fixture);
                if (!await Task.Run(() => fixture.WaitForExit(3000)))
                    throw new Exception("Fixture failed to exit");
                Check(!granted.IsValid(), "Closed targets invalidate access");
                var again = await remote.Request(CancellationToken.None, 100);
                Check(again == null && remote.Shared == null, "A closed target is never silently reused");
            }
            finally
            {
                if (remote != null)
                {
                    remote.AllowClose = true;
                    remote.W.Close();
                }
                if (local != null)
                    local.W.Close();
                Demo.Close(fixture);
            }
        }
    }
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--practice")
            return Entry.Main(args);
        if (args.Length != 1 || !Directory.Exists(args[0]))
            return 2;
        var dir = Path.Combine(Path.GetFullPath(args[0]), "grant-" + Guid.NewGuid().ToString("N"));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke((Action)(async () =>
        {
            int result = 0;
            try
            {
                await Run(dir);
                Console.WriteLine(count + " grant checks passed");
            }
            catch (Exception e) { Console.Error.WriteLine(e); result = 1; }
            app.Shutdown(result);
        }));
        return app.Run();
    }
}
