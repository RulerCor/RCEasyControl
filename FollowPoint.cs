using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

internal sealed class FollowPoint
{
    internal enum Request
    {
        None, Click, TurnOn, TurnOff, Unclear
    }

    internal const string AskAgain = "请先选中目标窗口，用「指给我看」重新指定一个按钮或复选框。";
    internal const string Expired = "刚才的位置已过期。" + AskAgain;
    const string Changed = "原位置已变化或控件已不可用。" + AskAgain;
    const string Ambiguous = "同名控件有变化，无法确定刚才指的是哪一个。" + AskAgain;
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(40);
    static readonly Regex HanSpaces = new Regex(@"(?<=[\u3400-\u9fff]) +(?=[\u3400-\u9fff])",
        RegexOptions.CultureInvariant, MatchTimeout);
    static readonly Regex Click = new Regex(
        @"\A(?:(?:请\s*)?(?:改成\s*)?(?:帮我\s*)?(?:点一下|点击|点)\s*(?:它|这个|这一个|这里|这处|刚(?:才|刚)(?:的)?那个(?:按钮)?)|" +
        @"(?:please\s+)?(?:(?:change (?:it|that) to|actually) )?(?:click|tap)\s+(?:it|this(?: one)?|here|that one|the one (?:you|we) just (?:found|located)))[。.!！]?\z",
        MatchOptions, MatchTimeout);
    static readonly Regex SwitchOn = new Regex(
        @"\A(?:(?:请\s*)?(?:帮我\s*)?(?:(?:打开|开启|勾选)(?:它|这个|这一项)|把(?:它|这个|这一项)(?:打开|开启|勾上))|" +
        @"(?:please\s+)?(?:turn (?:it|this) on|turn on (?:it|this)|check (?:it|this)))[。.!！]?\z", MatchOptions, MatchTimeout);
    static readonly Regex SwitchOff = new Regex(
        @"\A(?:(?:请\s*)?(?:帮我\s*)?(?:(?:关闭|关掉|取消勾选)(?:它|这个|这一项)|把(?:它|这个|这一项)(?:关上|关闭|关掉|取消勾选))|" +
        @"(?:please\s+)?(?:turn (?:it|this) off|turn off (?:it|this)|uncheck (?:it|this)))[。.!！]?\z", MatchOptions, MatchTimeout);
    static readonly Regex ActionWord = new Regex(
        @"点|點|按下|按一下|单击|双击|打开|开启|关闭|关掉|勾选|勾上|切换|\b(?:click|tap|press|turn|uncheck|check)\b", MatchOptions, MatchTimeout);
    static readonly Regex ReferenceWord = new Regex(
        @"(?<!其)它|(?:点一下|点击|点|按下|按一下)\s*[他她](?![\p{L}\p{N}])|这个|这一个|这一处|这里|这处|那个|那一个|那里|那处|" +
        @"刚才|刚刚|上一[个处]|上个|另一个|\b(?:it|this|here|that|there|the (?:last|previous) one)\b",
        MatchOptions, MatchTimeout);
    static readonly string[] ReadLabels =
    {
        "查询", "搜索", "查找", "查看", "预览",
        "query", "search", "find", "view", "preview"
    };

    static readonly string[] SwitchLabels =
    {
        "深色模式", "夜间模式", "只看直达", "dark mode", "night mode", "direct only"
    };

    internal static Request Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Request.None;
        try
        {
            string words = text.Trim().Normalize(NormalizationForm.FormKC);
            if (words.Length <= 240 && words.All(c => c == ' ' || !char.IsControl(c) && !char.IsWhiteSpace(c)) &&
                !words.Contains("…"))
            {
                string phrase = HanSpaces.Replace(words, "");
                if (Click.IsMatch(phrase))
                    return Request.Click;
                if (SwitchOn.IsMatch(phrase))
                    return Request.TurnOn;
                if (SwitchOff.IsMatch(phrase))
                    return Request.TurnOff;
            }
            if (ActionWord.IsMatch(words) && ReferenceWord.IsMatch(words))
                return Request.Unclear;
        }
        catch (ArgumentException) { return Request.Unclear; }
        catch (RegexMatchTimeoutException) { return Request.Unclear; }
        return Request.None;
    }

    internal bool IsSwitch => button.op == "toggle";
    internal string Hint => IsSwitch
        ? "可说「打开它」或「关闭它」，再点「帮我做」核对开关状态。"
        : "可说或输入「帮我点它」，再点「帮我做」核对本次操作。";

    internal static bool? Desired(Request request)
    {
        if (request == Request.TurnOn)
            return true;
        if (request == Request.TurnOff)
            return false;
        return null;
    }

    readonly Target target;
    readonly IntPtr window;
    readonly int process;
    readonly long started;
    readonly bool classic;
    readonly Item button;
    readonly Item[] sameName;
    readonly DateTime observed;

    FollowPoint(View view, Item button)
    {
        target = view.target;
        window = target.H;
        process = target.Pid;
        started = target.Start;
        classic = view.classic;
        this.button = button;
        observed = view.created;
        sameName = NamedControls(view, button).ToArray();
    }

    internal static FollowPoint Bind(Frame frame, Item item, out string problem)
    {
        problem = "刚才的位置不支持指代点击。请明确写出要操作的控件。";
        if (item.op == "toggle")
        {
            problem = "仅支持状态明确的指定本机复选框。请用完整控件名称重新操作。";
            if (!AllowedSwitch(frame.View, item) || item.bounds.IsEmpty)
                return null;
            var known = new FollowPoint(frame.View, item);
            if (known.sameName.Length != 1)
            {
                problem = Ambiguous;
                return null;
            }
            problem = null;
            return known;
        }
        if (item.kind != "Button" || item.op != "press" || item.bounds.IsEmpty ||
            item.hwnd == IntPtr.Zero && item.node == null)
            return null;
        problem = "无法确认该按钮只用于查询或查看。请明确写出要操作的控件。";
        string label = Label(item.name);
        if (!ReadLabels.Contains(label, StringComparer.OrdinalIgnoreCase) ||
            !string.Equals(label, Label(item.nativeName), StringComparison.OrdinalIgnoreCase) ||
            Runbook.IsRisk(item.name) || Runbook.IsRisk(item.nativeName))
            return null;
        problem = null;
        return new FollowPoint(frame.View, item);
    }

    static string Label(string name)
    {
        try
        {
            return (name ?? "").Trim().Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException) { return ""; }
    }

    // Use the state returned by the provider, never parse a label that looks like a state.
    internal static bool AllowedSwitch(View view, Item item) =>
        !view.truncated && view.crop == Int32Rect.Empty && item.kind == "CheckBox" && item.checkState.HasValue &&
        (view.classic && item.hwnd != IntPtr.Zero && item.IsDirect("toggle") ||
            view.wpf && item.wpfCheckBox && item.node != null && item.hwnd == IntPtr.Zero && !item.IsDirect("toggle") && !item.bounds.IsEmpty) &&
        item.op == "toggle" && !string.IsNullOrEmpty(item.rid) &&
        SwitchLabels.Contains(item.nativeName, StringComparer.OrdinalIgnoreCase) &&
        !Runbook.IsRisk(item.nativeName) && item.name == item.nativeName + (item.checkState.Value ? " [On]" : " [Off]");

    internal static void CheckReceipt(View before, View view, Item original, bool desired)
    {
        var same = view.items.Where(row => row.rid == original.rid).Take(2).ToArray();
        Desktop.Require(ReferenceEquals(view.target, before.target) && view.classic == before.classic && view.created >= before.created &&
            same.Length == 1 && same[0].id == original.id && AllowedSwitch(view, same[0]) &&
            same[0].wpfCheckBox == original.wpfCheckBox && (!original.wpfCheckBox || same[0].bounds == original.bounds) &&
            same[0].checkState == desired && Desktop.SameItem(original, same[0], selectionReceipt: true) &&
            NamedControls(view, original).Take(2).Count() == 1,
            "没有读到预期的勾选状态。已停止，请核对目标窗口。");
    }

    static IEnumerable<Item> NamedControls(View view, Item original)
    {
        bool toggle = original.op == "toggle";
        string label = Label(toggle ? original.nativeName : original.name);
        return view.items.Where(item => item.kind == original.kind &&
            string.Equals(label, Label(toggle ? item.nativeName : item.name), StringComparison.OrdinalIgnoreCase));
    }

    internal TimeSpan Remaining(DateTime utcNow)
    {
        TimeSpan elapsed = utcNow - observed;
        Desktop.Require(elapsed >= TimeSpan.Zero && elapsed < Lifetime, Expired);
        return Lifetime - elapsed;
    }

    internal Item Revalidate(View view, DateTime utcNow)
    {
        Remaining(utcNow);
        Desktop.Require(ReferenceEquals(view.target, target) && target.H == window &&
            target.Pid == process && target.Start == started && view.classic == classic &&
            view.created >= observed && view.crop == Int32Rect.Empty, Changed);
        Desktop.Require(!view.truncated, "控件列表不完整，无法核对刚才的位置。" + AskAgain);
        var current = view.items.Where(item => item.id == button.id).Take(2).ToArray();
        Desktop.Require(current.Length == 1 && SameButton(button, current[0]) &&
            view.items.Count(item => item.rid == button.rid) == 1, Changed);
        Desktop.Require(!IsSwitch || AllowedSwitch(view, current[0]), Changed);
        var names = NamedControls(view, button).ToArray();
        Desktop.Require(names.Length == sameName.Length &&
            sameName.All(before => names.Count(after => SameButton(before, after)) == 1), Ambiguous);
        return current[0];
    }

    // The dispatcher uses the retained provider for the final live validation.
    internal Item RevalidateForDispatch(View view, DateTime utcNow)
    {
        Revalidate(view, utcNow);
        return button;
    }

    static bool SameButton(Item before, Item after) => before.id == after.id &&
        before.bounds == after.bounds && before.nativeName == after.nativeName && before.checkState == after.checkState &&
        before.wpfCheckBox == after.wpfCheckBox && Desktop.SameItem(before, after);
}
