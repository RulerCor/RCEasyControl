using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// There are deliberately no Target, Session, pointer or control references here.
// The sole outbound capability of a lesson is a cropped JPEG plus the approved
// question. The receiving UI treats all returned coordinates as decoration.
sealed class LessonChannel : IDisposable
{
    internal const int MaxPictures = 20, MaxBytes = 3 * 1024 * 1024, MinGap = 1500;
    internal const int SmallSide = 24;
    static readonly Regex Position = new Regex(@"(?:^|\r?\n)\[\[([0-9]{1,4}),([0-9]{1,4})\]\]\s*\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    static readonly VisualDelta.Options Meaningful = new VisualDelta.Options(
        brightnessTolerance: 14, colorTolerance: 22, minimumChangedPixels: 12, minimumChangedFraction: .003);

    internal static string ReadCaption(string answer, out Point? mark)
    {
        mark = null;
        answer = answer ?? "";
        if (answer.Length > 8192)
            return "";
        var m = Position.Match(answer);
        if (!m.Success)
            return answer;
        if (int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var x) &&
            int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && x <= 1000 && y <= 1000)
            mark = new Point(x / 1000d, y / 1000d);
        return answer.Substring(0, m.Index).TrimEnd();
    }

    internal static Int32Rect Area(BitmapSource source, Int32Rect selected)
    {
        if (source == null || !source.IsFrozen || source.Format != PixelFormats.Bgra32 ||
            source.PixelWidth > 1440 || source.PixelHeight > 1440)
            throw new InvalidOperationException("没有可核对的本机画面。");
        var box = selected == Int32Rect.Empty ? new Int32Rect(0, 0, source.PixelWidth, source.PixelHeight) : selected;
        if (box.X < 0 || box.Y < 0 || box.Width < SmallSide || box.Height < SmallSide ||
            box.X > source.PixelWidth - box.Width || box.Y > source.PixelHeight - box.Height)
            throw new InvalidOperationException("请在画面内选择至少 24 × 24 像素的范围。");
        return box;
    }

    internal static BitmapSource Crop(BitmapSource source, Int32Rect selected)
    {
        var box = Area(source, selected);
        if (box.Width == source.PixelWidth && box.Height == source.PixelHeight)
            return source;
        // Materialize only the approved rectangle. No thumbnail or metadata can
        // refer back to a hidden source in the encoded output.
        int stride = checked(box.Width * 4);
        var bytes = new byte[stride * box.Height];
        source.CopyPixels(box, bytes, stride, 0);
        try
        {
            var result = BitmapSource.Create(box.Width, box.Height, 96, 96, PixelFormats.Bgra32, null, bytes, stride);
            result.Freeze();
            return result;
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    readonly RealtimeLink link;
    readonly Func<bool> allowed;
    readonly CancellationTokenSource life;
    readonly CancellationToken token;
    readonly CancellationTokenRegistration revoke;
    readonly bool follow;
    readonly string question;
    readonly Stopwatch time = Stopwatch.StartNew();
    readonly Int32Rect area;
    readonly int width, height, budget;
    int disposed, encoding, submitted, payload;
    long lastTick;
    BitmapSource last;
    volatile bool halfAccepted;
    internal int Submitted => submitted;
    internal int Payload => payload;
    internal bool Following => follow;
    internal bool Full => submitted >= MaxPictures || payload >= MaxBytes;
    internal bool RequiresResume => PauseForBudget(Read().ChargedTokens);
    internal bool CanSend => Read().Status != RealtimeLink.Phase.Closed;
    internal bool IsLatest(BitmapSource frame) => frame != null && ReferenceEquals(last, frame) && CanSend;
    internal RealtimeLink.Snapshot Read()
    {
        if (!HasGrant())
        {
            link.Dispose();
            Dispose();
        }
        return link.Read();
    }
    internal int Budget => budget;

    bool HasGrant() => !token.IsCancellationRequested && Volatile.Read(ref disposed) == 0 &&
        time.Elapsed < TimeSpan.FromMinutes(2) && allowed();
    bool PauseForBudget(long charged) => !halfAccepted && charged * 2 >= budget && charged < budget;

    LessonChannel(RealtimeLink remote, string text, bool changes, Int32Rect area, BitmapSource first,
        Func<bool> active, int limit, CancellationToken stop)
    {
        link = remote;
        question = text;
        follow = changes;
        this.area = area;
        width = first.PixelWidth;
        height = first.PixelHeight;
        budget = limit;
        allowed = active;
        life = CancellationTokenSource.CreateLinkedTokenSource(stop);
        token = life.Token;
        life.CancelAfter(120000);
        revoke = token.Register(remote.Dispose);
    }

    internal static async Task<LessonChannel> Open(RealtimeLink.Options options, bool approved, bool subsequentChanges,
        string prompt, BitmapSource reviewed, Int32Rect selected, Func<bool> active, CancellationToken stop)
    {
        if (!approved || active == null || !active() || !stop.CanBeCanceled || options == null || options.EnablePcm16Input)
            throw new UnauthorizedAccessException("请先核对讲解服务和本次共享范围。");
        stop.ThrowIfCancellationRequested();
        var allowedArea = Area(reviewed, selected);
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 1200)
            throw new ArgumentException("请填写本次问题，最多 1200 个字符。");
        var next = new RealtimeLink.Options
        {
            Endpoint = options.Endpoint,
            Model = options.Model,
            BearerKey = options.BearerKey,
            ConnectTimeout = options.ConnectTimeout,
            TurnTimeout = options.TurnTimeout,
            SessionTokenBudget = options.SessionTokenBudget,
            UseSystemProxy = options.UseSystemProxy,
            SystemProxyProvider = options.SystemProxyProvider,
            ExplanationOnly = true
        };
        var uri = RealtimeLink.ResolveEndpoint(next.Endpoint, next.Model, next.BearerKey);
        if (!uri.IsLoopback && string.IsNullOrWhiteSpace(next.BearerKey))
            throw new ArgumentException("请输入该服务的专用密钥。");
        var remote = await RealtimeLink.ConnectAsync(next, stop).ConfigureAwait(false);
        LessonChannel channel = null;
        try
        {
            channel = new LessonChannel(remote, prompt, subsequentChanges, allowedArea, reviewed, active, next.SessionTokenBudget, stop);
            if (!channel.CanSend || !await channel.Consider(reviewed).ConfigureAwait(false))
                throw new OperationCanceledException("讲解授权已取消。");
            return channel;
        }
        catch
        {
            if (channel != null)
                channel.Dispose();
            else
                remote.Dispose();
            throw;
        }
    }

    internal void Resume(bool confirmed)
    {
        if (!confirmed || !CanSend || !RequiresResume)
            throw new InvalidOperationException("无法继续本次讲解。");
        halfAccepted = true;
    }

    // Called only by a single presenter. At most one encoding or response
    // can be pending. A busy provider never produces a queue of old images.
    internal async Task<bool> Consider(BitmapSource current)
    {
        if (!CanSend || Interlocked.Exchange(ref encoding, 1) != 0)
            return false;
        try
        {
            if (current == null || current.PixelWidth != width || current.PixelHeight != height)
            {
                Dispose();
                throw new InvalidOperationException("画面尺寸已改变，请重新选择。");
            }
            if (last != null)
            {
                var status = link.Read();
                bool ready = status.Status == RealtimeLink.Phase.Completed || status.Status == RealtimeLink.Phase.RateLimited;
                if (!follow || Full || PauseForBudget(status.ChargedTokens) || status.ChargedTokens >= budget ||
                    !ready || status.RetryAfter > TimeSpan.Zero ||
                    ReferenceEquals(current, last) || time.ElapsedMilliseconds - lastTick < MinGap)
                    return false;
            }
            var prior = last;
            lastTick = time.ElapsedMilliseconds;
            var encoded = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (prior != null && !VisualDelta.Compare(prior, current, area, Meaningful, token).Changed)
                    return null;
                var chosen = Crop(current, area);
                token.ThrowIfCancellationRequested();
                if (Math.Max(chosen.PixelWidth, chosen.PixelHeight) > 960)
                {
                    double ratio = 960d / Math.Max(chosen.PixelWidth, chosen.PixelHeight);
                    var scaled = new TransformedBitmap(chosen, new ScaleTransform(ratio, ratio));
                    scaled.Freeze();
                    chosen = scaled;
                }
                return Native.Encode(chosen);
            }, token).ConfigureAwait(false);
            if (encoded == null)
                return false;
            try
            {
                if (!CanSend)
                    return false;
                if (encoded.Length > 512 * 1024 || encoded.Length > MaxBytes - payload)
                    throw new InvalidOperationException("画面已超出本次流量限制。可缩小框选范围后重新提问。");
                var info = new RealtimeLink.Observation(Guid.NewGuid().ToString("N"), DateTime.UtcNow, Array.Empty<RealtimeLink.Control>());
                try
                {
                    link.StartScoped(question, "", info, false, encoded, true, HasGrant, token);
                }
                catch (InvalidOperationException) when (!CanSend) { return false; }
                last = current;
                if (Volatile.Read(ref disposed) != 0)
                    last = null;
                lastTick = time.ElapsedMilliseconds;
                submitted++;
                payload += encoded.Length;
                return true;
            }
            finally { Array.Clear(encoded, 0, encoded.Length); }
        }
        finally { Volatile.Write(ref encoding, 0); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        life.Cancel();
        revoke.Dispose();
        link.Dispose();
        last = null;
        life.Dispose();
    }
}
