using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

// Only split a complete, explicit request into its original clauses. A model
// classifies the request and each clause independently. A window title or a
// model reply cannot create another task, and quoted text is always data.
internal static class ParallelRequest
{
    const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static Regex Rx(string pattern) => new Regex(pattern, Flags, TimeSpan.FromMilliseconds(45));
    // A background instruction before the group applies to every member.
    // Within the list each clause retains its own foreground/background wording.
    static readonly Regex Start = Rx(@"\A(?:(?:请(?:你)?|麻烦(?:你)?|帮我|给我|现在|请帮忙|please\b)\s*){0,3}" +
        @"(?:(?<bg>全程在后台|都在后台|在后台|后台|不切换窗口|不要抢焦点|不要打扰我|in (?:the )?background\b)[，,：:\s]*)?" +
        @"(?:(?:同时|并行)(?:(?<bg>全程在后台|都在后台|在后台(?=完成|处理|执行))\s*)?(?:处理|执行|完成|做)?(?:以下|这些|这)?(?:[两二三四五六23456](?:个|项|件))?(?:任务|件事|事)?|一边|in parallel\b|simultaneously\b)[：:，,\s]*");
    static readonly Regex Another = Rx(@"\A(?:请\s*)?(?:同时(?:再)?|并行(?:再)?|另外(?:再)?|还有(?:再)?|再(?:帮我)?来(?:一项|一个任务)|顺便(?:再)?|一边|meanwhile\b|in parallel\b|also\b)[，,：:\s]*");
    static readonly Regex Divide = Rx(@"(?:[。；;，,\n]\s*)?(?:同时(?:再)?|另外(?:再)?|并行(?:再)?|一边|meanwhile\b|in parallel\b)(?:[：:，,]\s*)?(?=\s*(?:请|帮|给|把|将|在|用|到|去|打开|切换|点击|后台|前台|让|in\s|open\s|switch\s|use\s|launch\s))");
    static readonly Regex Listed = Rx(@"(?:[；;\n]+\s*|[，,]\s*(?:和|以及|并且)?(?=(?:在|用|到|去|打开|点击|后台|前台|in\s|open\s|use\s|launch\s)))");
    static readonly Regex Independent = Rx(@"\A(?:(?:请(?:你)?|帮我|给我|先|再|在后台|在前台|后台|前台|直接|请帮忙|麻烦你)\s*){0,5}(?:(?:在|到|用|使用|去|把|将|让|打开|启动|切换到|点击任务栏|点开任务栏|进入|前往)\s*.{1,128}|(?:in|open|switch to|use|launch)\s+\S.{0,120})");
    static readonly Regex NotIndependent = Rx(@"(?:(?:完成|结束|执行)后再|之后再|然后再|取消这|不要同时|不是同时|不需要|不要|无需|别再|先不|不执行|不要执行|暂不|(?:输入|键入|粘贴|写下|发送|改成|改为|抄写)(?:这|以下|如下|下列|整|原文|文字|内容|文本|句子|[：:])|(?:这|整|原)(?:整)?(?:句|段)(?:话|内容|文本|文字)|(?:说|写)的是|只(?:是|要|需)(?:说|复述|讲|写|解释)|\b(?:type|paste|enter|insert|send|write)\s+(?:the\s+)?(?:following|this|these)\b|仅作为|以下(?:内容|文字)|先别|假设|如果|不要动|只预览|指给我看|如何|翻译|转述|instead\b|do not\b|don't\b|after that\b)");
    internal static bool Also(string words)
    {
        if (string.IsNullOrWhiteSpace(words) || words.Length > 8000) return false;
        try { return Another.IsMatch(words.TrimStart()); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    static string Outside(string words)
    {
        // Keep positions in the original UTF-16 string. Never split inside a
        // payload, a path in quotes, a code span, or an incompletely typed quote.
        var buffer = words.ToCharArray();
        var stack = new Stack<char>();
        const string open = "“「『‘\"'（(【[《" + "\u0060";
        const string close = "”」』’\"'）)】]》" + "\u0060";
        for (int i = 0; i < buffer.Length; i++)
        {
            char c = buffer[i];
            if (stack.Count > 0 && c == '\\' && i + 1 < buffer.Length)
            {
                buffer[i] = buffer[i + 1] = '·';
                ++i;
                continue;
            }
            if (stack.Count > 0 && c == stack.Peek()) { stack.Pop(); buffer[i] = '·'; continue; }
            int index = open.IndexOf(c);
            if (index >= 0)
            {
                if (stack.Count >= 16) return null;
                stack.Push(close[index]);
                buffer[i] = '·';
            }
            else if (stack.Count > 0) buffer[i] = '·';
            else if (close.IndexOf(c) >= 0) return null;
        }
        return stack.Count == 0 ? new string(buffer) : null;
    }

    internal static string[] Split(string source) => Split(source, out _);

    internal static string[] Split(string source, out bool background)
    {
        background = false;
        if (string.IsNullOrWhiteSpace(source) || source.Length > 8000) return null;
        try
        {
            string original = source.Trim();
            string words = Outside(original);
            if (words == null || AppRequest.Corrected(words)) return null;
            var prefix = Start.Match(words);
            int offset = prefix.Success ? prefix.Length : 0;
            var body = words.Substring(offset);
            if (NotIndependent.IsMatch(body)) return null;
            var dividers = Divide.Matches(body);
            if (dividers.Count == 0 && prefix.Success) dividers = Listed.Matches(body);
            if (dividers.Count < 1) return null;
            var pieces = new List<string>();
            int start = 0;
            for (int index = 0; index <= dividers.Count; ++index)
            {
                var mark = index == dividers.Count ? null : dividers[index];
                int end = mark?.Index ?? body.Length;
                var visible = body.Substring(start, end - start).Trim();
                if (!Independent.IsMatch(visible)) return null;
                string part = original.Substring(offset + start, end - start).Trim();
                pieces.Add(part);
                if (mark != null) start = mark.Index + mark.Length;
            }
            background = prefix.Groups["bg"].Success;
            return pieces.ToArray();
        }
        catch (RegexMatchTimeoutException) { return null; }
    }
}
