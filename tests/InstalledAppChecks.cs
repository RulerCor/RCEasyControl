using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using Result = InstalledApps.Result;

internal static class InstalledAppChecks
{
    const string Native = @"P:\Synthetic Apps";
    const string X86 = @"Q:\Synthetic Apps (x86)";
    const string WeChat = Native + @"\Tencent\Weixin\Weixin.exe";
    const string LegacyChat = X86 + @"\Tencent\WeChat\WeChat.exe";
    const string Work = X86 + @"\WXWork\WXWork.exe";
    const string Qq = Native + @"\Tencent\QQNT\QQ.exe";
    const string Edge = X86 + @"\Microsoft\Edge\Application\msedge.exe";
    const string Tencent = "Tencent Technology (Shenzhen) Company Limited";
    const string Microsoft = "Microsoft Corporation";
    const string Notepad = "Microsoft.WindowsNotepad_8wekyb3d8bbwe";
    const string Calculator = "Microsoft.WindowsCalculator_8wekyb3d8bbwe";
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    static int assertions;

    sealed class Fixture : InstalledApps.IPlatform
    {
        public bool IsUnelevated { get; set; } = true;
        internal string NativeRoot = Native;
        internal string X86Root = X86;
        internal readonly List<string> Inspected = new List<string>();
        internal readonly List<string> Packages = new List<string>();
        internal readonly List<string> Sent = new List<string>();
        internal readonly List<string> Released = new List<string>();
        internal readonly Dictionary<string, Func<InstalledApps.Launch>> Images =
            new Dictionary<string, Func<InstalledApps.Launch>>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Store = new HashSet<string>(StringComparer.Ordinal);
        internal Action<string> DuringInspect;
        internal Action DuringSend;
        internal Result SendResult = Result.Started;
        internal int RootReads;

        public string ProgramFiles(bool x86)
        {
            RootReads++;
            return x86 ? X86Root : NativeRoot;
        }

        public InstalledApps.Launch Inspect(string path, CancellationToken token)
        {
            Inspected.Add(path);
            DuringInspect?.Invoke(path);
            return Images.TryGetValue(path, out var image) ? image() : null;
        }

        public InstalledApps.Launch FindPackagedApp(string family, CancellationToken token)
        {
            Packages.Add(family);
            return Store.Contains(family) ? Prepare(family) : null;
        }

        internal void AddImage(string path, string publisher = Tencent, string organization = null, string original = null)
        {
            Images.Add(path, () => Prepare(path, publisher, organization ?? publisher, original ?? Path.GetFileName(path)));
        }

        InstalledApps.Launch Prepare(string target, string publisher = null, string organization = null, string original = null) =>
            new InstalledApps.Launch(() =>
            {
                Sent.Add(target);
                DuringSend?.Invoke();
                return SendResult;
            }, () => Released.Add(target), publisher, organization, original);
    }

    public static int Main()
    {
        try
        {
            NamesAndIsolation();
            IdentityAndAmbiguity();
            TrustAndPathRejection();
            ProtectedAcl();
            CancellationAndDispatch();
            Console.WriteLine("RCEasyControl InstalledAppChecks: " + assertions + " assertions passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static Result Open(Fixture fixture, string name, CancellationToken token = default) =>
        InstalledApps.OpenAsync(name, token, fixture).GetAwaiter().GetResult();

    static void NamesAndIsolation()
    {
        var fixture = new Fixture();
        fixture.AddImage(WeChat);
        fixture.AddImage(Work, "Tencent Technology(Shenzhen) Company Limited");
        fixture.AddImage(Qq);
        fixture.AddImage(Edge, Microsoft);
        fixture.Store.UnionWith(new[] { Notepad, Calculator });

        Expect(Result.Started, Open(fixture, "微 信"), "ASR spacing");
        Expect(Result.Started, Open(fixture, " ＷｅＣｈａｔ "), "full-width alias");
        Expect(Result.Started, Open(fixture, "企業微信"), "enterprise identity");
        Expect(Result.Started, Open(fixture, "WeChat Work"), "enterprise English alias");
        Expect(Result.Started, Open(fixture, "腾讯ＱＱ"), "QQ identity");
        Expect(Result.Started, Open(fixture, "Microsoft Edge"), "explicit browser");
        Expect(Result.Started, Open(fixture, "記 事 本"), "Notepad package");
        Expect(Result.Started, Open(fixture, "計算機"), "Calculator package");
        Check(fixture.Sent.SequenceEqual(new[] { WeChat, WeChat, Work, Work, Qq, Edge, Notepad, Calculator }),
            "exact application identities and one dispatch per explicit request");
        Check(fixture.Packages.SequenceEqual(new[] { Notepad, Calculator }), "only two exact package families");
        Check(fixture.Released.SequenceEqual(fixture.Sent), "prepared launches released after send");

        fixture = new Fixture();
        foreach (string input in new[] { "浏览器", "browser", "默认浏览器", "Chrome" })
            Expect(Result.Unavailable, Open(fixture, input), "generic or unsupported browser " + input);
        foreach (string input in new[]
        {
            null, "", "微信和企业微信", "微", "微信？", "不打开微信", "打开微信", "微信\nQQ", "\uD800",
            @"C:\Temp\Weixin.exe", @"..\WeChat.exe", "WeChat.exe", "微信 --foo", "微信; calc",
            "https://example.invalid", "weixin://", "WeChat.lnk", "微信.cmd", "微信\u0000", new string('微', 65)
        })
            Expect(Result.Unavailable, Open(fixture, input), "reject arbitrary target text");
        Check(fixture.RootReads == 0 && fixture.Inspected.Count == 0 && fixture.Packages.Count == 0 &&
            fixture.Sent.Count == 0, "invalid and generic input perform no discovery");
    }

    static void IdentityAndAmbiguity()
    {
        var fixture = new Fixture();
        fixture.AddImage(LegacyChat);
        fixture.AddImage(Work);
        Expect(Result.Started, Open(fixture, "微信"), "supported legacy client");
        Check(fixture.Sent.SequenceEqual(new[] { LegacyChat }) && !fixture.Inspected.Contains(Work),
            "personal WeChat does not probe enterprise WeChat");
        fixture.AddImage(WeChat);
        fixture.Sent.Clear();
        fixture.Released.Clear();
        Expect(Result.Ambiguous, Open(fixture, "微信"), "distinct verified old and new installs");
        Check(fixture.Sent.Count == 0 && fixture.Released.Count == 2, "ambiguous candidates both disposed");

        fixture = new Fixture { X86Root = Native.ToLowerInvariant() + "\\" };
        fixture.AddImage(WeChat);
        Expect(Result.Started, Open(fixture, "微信"), "same root reported twice");
        Check(fixture.Inspected.Distinct(StringComparer.OrdinalIgnoreCase).Count() == fixture.Inspected.Count,
            "same path verified once");

        fixture = new Fixture();
        fixture.AddImage(Work);
        Expect(Result.Unavailable, Open(fixture, "微信"), "enterprise-only installation");
        Expect(Result.Unavailable, Open(fixture, "记事本"), "known package absent");
        Check(fixture.Sent.Count == 0, "no fallback to similar identity");
    }

    static void TrustAndPathRejection()
    {
        var fixture = new Fixture();
        fixture.AddImage(WeChat, Tencent + " Lookalike");
        fixture.AddImage(LegacyChat, Tencent, "Other Organization");
        Expect(Result.Unavailable, Open(fixture, "微信"), "publisher CN and organization checked exactly");
        Check(fixture.Sent.Count == 0 && fixture.Released.Count == 2, "untrusted publisher resources released");

        fixture = new Fixture();
        fixture.AddImage(WeChat, original: "WXWork.exe");
        fixture.AddImage(LegacyChat);
        Expect(Result.Started, Open(fixture, "微信"), "same signer does not imply same app");
        Check(fixture.Sent.SequenceEqual(new[] { LegacyChat }), "wrong version identity excluded");

        fixture = new Fixture { NativeRoot = @"\\example.invalid\Apps", X86Root = @"Q:\Synthetic\..\Apps" };
        Expect(Result.Unavailable, Open(fixture, "微信"), "nonlocal or noncanonical roots");
        Check(fixture.Inspected.Count == 0, "unsafe root rejected before probing");

        fixture = new Fixture { IsUnelevated = false };
        fixture.AddImage(WeChat);
        fixture.Store.Add(Calculator);
        Expect(Result.Unavailable, Open(fixture, "微信"), "elevated host rejects desktop launch");
        Expect(Result.Unavailable, Open(fixture, "计算器"), "elevated host rejects packaged launch");
        Check(fixture.RootReads == 0 && fixture.Packages.Count == 0, "elevated host performs no discovery");
    }

    static void ProtectedAcl()
    {
        Check(Acl("O:SYD:(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)"), "standard protected directory");
        Check(Acl("O:BAD:(A;OICIIO;FA;;;CO)(A;;FRFX;;;AU)"), "inherit-only entries are checked on descendants");
        Check(Acl("O:SYD:(A;;0x4;;;AU)", true), "root can allow creation of sibling directories");
        Check(!Acl("O:SYD:(A;;0x4;;;AU)"), "installation directories cannot grant child creation");
        Check(!Acl("O:SYD:(A;;0x40;;;AU)", true), "root cannot grant child deletion");
        Check(!Acl("O:SYD:(A;;0x100;;;BU)"), "untrusted write attributes rejected");
        Check(!Acl("O:SYD:(A;;GW;;;WD)"), "generic write rejected");
        Check(!Acl("O:S-1-5-21-1-2-3-1001D:(A;;FRFX;;;BU)"), "untrusted owner rejected");
        Check(!Acl("O:SY"), "absent DACL rejected");
        Check(!Acl("O:SYD:(A;;0x40000;;;AU)"), "untrusted ACL changes rejected");
        Check(!Acl("O:SYD:(A;;0x80000;;;AU)"), "untrusted owner changes rejected");
    }

    static bool Acl(string sddl, bool driveRoot = false) =>
        InstalledApps.HasProtectedAcl(new RawSecurityDescriptor(sddl), driveRoot);

    static void CancellationAndDispatch()
    {
        var fixture = new Fixture();
        fixture.AddImage(WeChat);
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            Expect(Result.Canceled, Open(fixture, "微信", cancellation.Token), "pre-canceled");
            Check(fixture.RootReads == 0 && fixture.Sent.Count == 0, "pre-canceled has no side effects");
        }

        using (var cancellation = new CancellationTokenSource())
        using (var entered = new ManualResetEventSlim())
        using (var resume = new ManualResetEventSlim())
        {
            fixture.DuringInspect = path =>
            {
                if (path != WeChat) return;
                entered.Set();
                if (!resume.Wait(Deadline)) throw new TimeoutException();
            };
            Task<Result> pending = InstalledApps.OpenAsync("微信", cancellation.Token, fixture);
            try
            {
                Check(entered.Wait(Deadline), "probe entered on worker");
                cancellation.Cancel();
            }
            finally { resume.Set(); }
            Check(pending.Wait(Deadline), "worker drains after canceled probe");
            Expect(Result.Canceled, pending.Result, "cancel during probe with prepared candidate");
            Check(fixture.Sent.Count == 0 && fixture.Released.SequenceEqual(new[] { WeChat }),
                "no delayed dispatch and candidate released");
        }

        fixture = new Fixture();
        fixture.AddImage(WeChat);
        using (var cancellation = new CancellationTokenSource())
        {
            fixture.DuringInspect = path => { if (path == LegacyChat) cancellation.Cancel(); };
            Expect(Result.Canceled, Open(fixture, "微信", cancellation.Token), "cancel after first candidate was selected");
            Check(fixture.Sent.Count == 0 && fixture.Released.SequenceEqual(new[] { WeChat }), "no start after final miss");
        }

        fixture = new Fixture { SendResult = Result.Uncertain };
        fixture.AddImage(WeChat);
        Expect(Result.Uncertain, Open(fixture, "微信"), "uncertain operating system response");
        Check(fixture.Sent.SequenceEqual(new[] { WeChat }), "uncertain response is never retried");

        fixture = new Fixture { SendResult = Result.Unavailable };
        fixture.AddImage(WeChat);
        Expect(Result.Unavailable, Open(fixture, "微信"), "definite failure to launch");
        Check(fixture.Sent.SequenceEqual(new[] { WeChat }), "definite failure is never retried");

        fixture = new Fixture { DuringSend = () => throw new IOException("synthetic error after dispatch") };
        fixture.AddImage(WeChat);
        Expect(Result.Uncertain, Open(fixture, "微信"), "failure beyond dispatch is uncertain");
        Check(fixture.Sent.SequenceEqual(new[] { WeChat }) && fixture.Released.SequenceEqual(fixture.Sent),
            "ambiguous dispatch failure still releases its lease once");

        fixture = new Fixture();
        fixture.AddImage(WeChat);
        using (var cancellation = new CancellationTokenSource())
        {
            fixture.DuringSend = cancellation.Cancel;
            Expect(Result.Started, Open(fixture, "微信", cancellation.Token), "acknowledged dispatch survives later cancellation");
            Check(fixture.Sent.SequenceEqual(new[] { WeChat }), "one dispatch after crossing commit point");
        }

        fixture = new Fixture();
        fixture.Store.Add(Calculator);
        using (var cancellation = new CancellationTokenSource())
        {
            fixture.DuringSend = () =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            };
            Expect(Result.Uncertain, Open(fixture, "计算器", cancellation.Token), "canceled response after dispatch is uncertain");
            Check(fixture.Sent.SequenceEqual(new[] { Calculator }), "no second activation after canceled response");
        }
    }

    static void Expect(Result expected, Result actual, string label) =>
        Check(expected == actual, label + " expected " + expected + ", got " + actual);

    static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        assertions++;
    }
}
