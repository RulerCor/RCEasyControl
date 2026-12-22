using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// Dictation produces an editable script. Control lookup and execution remain with the runbook.
static class Spoken
{
    public static string[] Examples => new[]
    {
        "在目的地输入上海，然后点击查询",
        "把目的地填成上海，点一下查询，等到出现已查询上海",
        "在第4个输入框输入苏州，然后按下查询",
        "点击第3个按钮",
        "切换只看直达，暂停一秒，核对「直达车次」",
        "set Destination to Shanghai, then click Query, then wait for Ready"
    };

    private const string Quoted = @"""[^""\r\n]*""|「[^」\r\n]*」|“[^”\r\n]*”";
    private const string Bare = @"[^""「」“”\s](?:[^""「」“”]*?[^""「」“”\s])??";
    private const string Operand = @"(?:" + Quoted + "|" + Bare + ")";
    private const string Target = @"(?<target>" + Operand + ")";
    private const string Value = @"(?<value>" + Operand + ")";
    private const string Number = @"(?:[0-9０-９]+|[零〇一二两三四五六七八九十百千万](?:\s*[零〇一二两三四五六七八九十百千万])*|one|two|three|four|five|six|seven|eight|nine|ten)";
    private const string Fraction = @"[0-9０-９]+[.．][0-9０-９]{1,3}";
    private const string OrdinalWord = @"first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth";
    private const string Write = @"(?:输\s*入(?!\s*框)|填\s*写)";
    private const string Click = @"(?:点\s*一\s*下|点\s*击|单\s*击|点(?!\s*(?:开|击|点|一\s*下)))";
    private const string Press = @"按\s*下";
    private const string Select = @"选\s*择";
    private const string Toggle = @"切\s*换(?!\s*(?:到|为))";
    private const string Next = @"然\s*后|接\s*着|随\s*后|接\s*下\s*来|再(?=\s*(?:点|按|选|切换|输|填|在|把|等|暂|核|打|关|删|展\s*开|收\s*起))|(?<![A-Za-z0-9_])(?:and\s+)?then(?![A-Za-z0-9_])";
    private const string Break = @"(?:[,，、;；。!！\r\n]+|\.(?=\s|\z))";

    private static Regex Pattern(string body) =>
        new Regex(body, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static Regex Rule(string body) => Pattern(@"\A(?:" + body + @")\z");

    private static readonly Regex Tokens = Pattern(Quoted + @"|(?:" + Break + @"\s*)?(?<next>" + Next + @")(?:\s*[,，])?|(?<break>" + Break + @")|(?<invalid>[""「」“”?？…])");
    private static readonly Regex Lead = Pattern(@"\A(?:请\s*(?:先\s*)?|先\s*|please\s+(?:first\s+)?|first\s+)");
    private static readonly Regex SetChinese = Rule(@"在\s*(?:(?<target>" + Quoted + @")\s*(?:里\s*面?|中)\s*|" + Target + @"\s*)" + Write + @"\s*" + Value +
        @"|把\s*" + Target + @"\s*(?:填\s*成|填\s*为|填\s*写\s*为|设\s*为|设\s*置\s*为|改\s*成)\s*" + Value);
    private static readonly Regex SetEnglish = Rule(@"(?:set|fill)\s+" + Target + @"\s+(?:to|with)\s+" + Value +
        @"|(?:type|enter)\s+" + Value + @"\s+into\s+" + Target +
        @"|(?:(?:set|type|enter)\s+(?<target>[#＃]\s*" + Number + @")|set\s+(?<target>" + Quoted + @"))\s+" + Value);
    private static readonly Regex WriteOnly = Rule(@"(?:" + Write + @"\s*|(?:type|enter)\s+)" + Value);
    private static readonly Regex Control = Rule(
        @"(?:(?<click>" + Click + @"\s*|(?:click|tap)\s+)|(?<press>" + Press + @"\s*|press\s+)|(?<select>" + Select + @"\s*|select\s+)|" +
        @"(?<toggle>" + Toggle + @"\s*|toggle\s+(?!(?:on|off)\b|[^""「“]+\s+(?:on|off)\z))|" +
        @"(?<expand>展\s*开\s*|expand\s+)|(?<collapse>收\s*起\s*|collapse\s+))" + Target);

    private static readonly Regex Observe = Rule(
        @"(?:(?<wait>等\s*(?:待|到)?\s*(?:出\s*现|显\s*示)\s*|(?<englishWait>wait\s+for\s+))|" +
        @"(?<gone>等\s*(?:待|到)?\s*消\s*失\s*|wait\s+gone\s+)|" +
        @"(?<verify>核\s*对\s*(?:一\s*下\s*)?|检\s*查\s*是\s*否\s*出\s*现\s*|(?:verify|check)\s+))" + Value +
        @"|等\s*(?:到|待)\s*" + Value + @"\s*(?:(?<wait>出\s*现)|(?<gone>消\s*失))" +
        @"|wait\s+until\s+" + Value + @"\s+(?:(?<wait>appears?)|(?<gone>disappears?|is\s+gone))");
    private static readonly Regex Pause = Rule(
        @"(?:暂\s*停|稍\s*等|等\s*(?:待)?|pause(?:\s+for)?|wait(?:\s+for)?)\s*(?:" +
        @"(?<half>半\s*秒(?:\s*钟)?|half\s+(?:a\s+)?second)|" +
        @"(?<amount>" + Number + @"|" + Fraction + @")\s*(?:毫\s*秒|ms|milliseconds?|(?<seconds>秒\s*(?:钟)?|s|secs?|seconds?)))" +
        @"|(?:暂\s*停|pause)\s+(?<amount>[0-9０-９]+)");
    private static readonly Regex DurationLike = Rule(@"(?:[-+]?[0-9０-９]+(?:[.．][0-9０-９]+)?|" + Number +
        @")\s*(?:ms|milliseconds?|s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?)");

    private static readonly Regex Id = Rule(@"(?:[#＃]|编\s*号)\s*(?<id>" + Number + ")");
    private static readonly Regex TypedId = Rule(@"第\s*(?<id>" + Number + @")\s*(?:个|号)\s*" +
        @"(?:(?<button>按\s*钮)|(?<edit>输\s*入\s*框|文\s*本\s*框)|(?<select>选\s*项)|(?<toggle>复\s*选\s*框|开\s*关))" +
        @"|(?:the\s+)?(?<id>" + OrdinalWord + @"|(?<digit>[0-9]+)(?<suffix>st|nd|rd|th))\s+" +
        @"(?:(?<button>button)|(?<edit>input(?:\s+field)?|text\s+box)|(?<select>option)|(?<toggle>check\s*box|switch))");
    private static readonly Regex UnclearTarget = Rule(
        @"(?:(?:这|那|上|下|前|后|最前|最后)(?:一)?个(?:按钮|控件|输入框|复选框|选项)?|这里|那里|它|" +
        @"(?:(?:左|右|上|下)(?:边|侧|面|方)|[左右][上下]角|中间|顶部|底部)(?:的?(?:按钮|控件|输入框|复选框|选项))?|" +
        @"按钮|控件|输入框|复选框|选项|(?:the\s+)?(?:button|input|control|field|text\s+box|option|checkbox)|" +
        @"(?:this|that|the\s+(?:next|last|previous))\s+(?:one|button|input|control|field|option|checkbox)|(?:the\s+one\s+)?on\s+the\s+(?:left|right)|it|this|that|here|there|" +
        @"(?:回车|空格|退格|删除键|方向键)(?:键)?|(?:the\s+)?(?:enter|return|esc|escape|tab|space|backspace|f[0-9]+)(?:\s+key)?|" +
        @"(?:鼠标)?(?:左键|右键|中键)|mouse|[0-9]+(?:\s+[0-9]+)?|(?:ctrl|alt|shift|win)\s*[+＋].+)");
    private static readonly Regex UnresolvedNumber = Pattern(@"\A(?:[#＃@＠]|编号|第[0-9零〇一二两三四五六七八九十百千万]|(?:the\s+)?(?:[0-9]+(?:st|nd|rd|th)|" + OrdinalWord + @")\s+(?:button|input|text|option|check|switch))");
    private static readonly Regex Sensitive = Pattern(
        @"取消|清除|清理|覆盖|导入|导出|重启|关机|终止进程|销毁|凭据|助记词|银行卡|身份证|令牌|" +
        @"\b(?:cancel|clear|wipe|overwrite|export|import|restart|reboot|shutdown|destroy|pin|passcode|otp|credential|secret)\b");
    private static readonly Regex Stop = Pattern(
        @"不要|不许|不用|不必|不想|不准|不需要|别(?:再|点|按|输|填|等|选|切|动|删|执行)|先别|取消|算了|停止|撤销|忽略|跳过|不对|不是|或者|或是|还是|要不|否则|然而|但是|如果|除非|随便|" +
        @"\b(?:do\s+not|don['’]t|never\s*mind|scratch\s+that|no\s+longer|not|cancel|stop|abort|skip|or|instead|unless|but|maybe|might)\b");
    private static readonly Regex EmbeddedCommand = Pattern(
        @"点击|点一下|单击|按下|切换|填写(?!区)|输入(?!框|区)|暂停|等到|等待出现|等待消失|核对|" +
        @"(?:并(?:且)?|同时|之后|接下来)(?:选|点|按|等|输|填|切|删|发|打|关|展开|收起|上传|下载|执行)|" +
        @"\b(?:(?:click|tap|press|select|toggle|type|enter|fill|wait|verify|pause)\s+|" +
        @"and\s+(?:open|close|expand|collapse|run|send|delete|submit|upload|download)\b|followed\s+by\b|into\b)");
    private static readonly Regex Repetition = Pattern(@"\A(?:" + Number + @")\s*次|\b(?:again|twice|thrice|[0-9]+\s+times)\z");
    private static readonly Regex SpeechQuestion = Pattern(@"(?:吗|呢|吧|可不可以|能不能|试试看)\z");
    private static readonly Regex SensitiveValue = Pattern(@"密码|口令|验证码|助记词|密钥|凭据|\b(?:password|passcode|pin|otp|secret\s+key|verification\s+code)\b");
    private static readonly Regex ChineseGap = Pattern(@"(?<=[\u3400-\u9fff])\s+(?=[\u3400-\u9fff])");
    private static readonly Regex Space = Pattern(@"\s+");
    private static readonly char[] QuoteMarks = { '"', '「', '」', '“', '”' };
    private static readonly char[] ScriptQuotes = { '「', '」' };
    private static readonly string[] Cardinals = { "", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten" };
    private static readonly string[] Ordinals = { "", "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth" };

    public static bool TryConvert(string words, out string script)
    {
        script = "";
        if (string.IsNullOrWhiteSpace(words) || words.Length > 8000 || !ValidTranscript(words))
            return false;

        var lines = new List<string>();
        int start = 0;
        words = words.Trim();
        try
        {
            foreach (Match token in Tokens.Matches(words))
            {
                if (token.Groups["invalid"].Success)
                    return false;
                if (!token.Groups["next"].Success && !token.Groups["break"].Success)
                    continue;

                if (!AddLine(words.Substring(start, token.Index - start), lines))
                    return false;
                start = token.Index + token.Length;
                if (start == words.Length && (token.Groups["next"].Success || !IsSentenceEnd(token.Value)))
                    return false;
            }
            if (start < words.Length && !AddLine(words.Substring(start), lines))
                return false;
        }
        catch (RegexMatchTimeoutException) { return false; }

        string candidate = string.Join("\n", lines);
        try
        {
            Instruction.Compile(candidate);
        }
        catch (Exception) { return false; } // Compile reports invalid scripts with Exception.
        script = candidate;
        return true;
    }

    private static bool ValidTranscript(string words)
    {
        for (int i = 0; i < words.Length; i++)
        {
            char c = words[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 == words.Length || !char.IsLowSurrogate(words[i + 1]) ||
                    CharUnicodeInfo.GetUnicodeCategory(words, i) == UnicodeCategory.Format ||
                    (char.ConvertToUtf32(c, words[i + 1]) & 0xffff) >= 0xfffe)
                    return false;
                i++;
                continue;
            }
            if (char.IsSurrogate(c) || char.IsControl(c) && c != '\t' && c != '\r' && c != '\n' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format || c == '\u2028' || c == '\u2029' ||
                c >= '\ufffe' || c >= '\ufdd0' && c <= '\ufdef')
                return false;
        }
        return true;
    }

    private static bool IsSentenceEnd(string mark)
    {
        foreach (char c in mark)
            if (c != '.' && c != '。' && c != '!' && c != '！')
                return false;
        return true;
    }

    private static bool AddLine(string clause, List<string> lines)
    {
        if (lines.Count == 32)
            return false;
        clause = Lead.Replace(clause.Trim(), "");
        Match match = SetChinese.Match(clause);
        if (!match.Success)
            match = SetEnglish.Match(clause);
        if (!match.Success)
            match = WriteOnly.Match(clause);
        if (match.Success)
        {
            string target = "";
            if (!ReadOperand(match.Groups["value"].Value, out string value, out bool quoted) || value.Length > 2000)
                return false;
            if (!quoted)
            {
                string check = ForChecks(value);
                if (SensitiveValue.IsMatch(check) || check[0] == '#' || check[0] == '@')
                    return false;
                value = SpokenDigits(value);
            }

            if (match.Groups["target"].Success && !ReadTarget(match.Groups["target"].Value, "输入", out target, out _))
                return false;
            lines.Add((target.Length == 0 ? "" : "在 " + target + " ") + "输入 " + value);
            return true;
        }

        match = Pause.Match(clause);
        if (match.Success)
        {
            decimal milliseconds;
            if (match.Groups["half"].Success)
                milliseconds = 500;
            else
            {
                string amount = match.Groups["amount"].Value;
                bool seconds = match.Groups["seconds"].Success;
                if (TryNumber(amount, out int count))
                    milliseconds = count;
                else if (!seconds || !decimal.TryParse(amount.Normalize(NormalizationForm.FormKC),
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out milliseconds))
                    return false;
                if (seconds)
                {
                    if (milliseconds > 10)
                        return false;
                    milliseconds *= 1000;
                }
            }
            if (milliseconds < 1 || milliseconds > 10000)
                return false;
            lines.Add("暂停 " + ((int)milliseconds).ToString(CultureInfo.InvariantCulture));
            return true;
        }

        match = Observe.Match(clause);
        if (match.Success)
        {
            if (!ReadOperand(match.Groups["value"].Value, out string value, out bool quoted) ||
                Array.IndexOf(ScriptQuotes, value[0]) >= 0 || Array.IndexOf(ScriptQuotes, value[value.Length - 1]) >= 0 ||
                SensitiveValue.IsMatch(ForChecks(value)) ||
                !quoted && match.Groups["englishWait"].Success && DurationLike.IsMatch(value))
                return false;

            string verb = match.Groups["gone"].Success ? "等待消失" : match.Groups["wait"].Success ? "等待出现" : "核对";
            if (!quoted && verb != "等待消失")
                value = PracticeResult(value, lines);
            lines.Add(verb + " " + value);
            return true;
        }

        match = Control.Match(clause);
        if (!match.Success)
            return false;
        string action = match.Groups["click"].Success ? "点击" : match.Groups["press"].Success ? "按下" :
            match.Groups["select"].Success ? "选择" : match.Groups["expand"].Success ? "展开" :
            match.Groups["collapse"].Success ? "收起" : "切换";
        if (!ReadTarget(match.Groups["target"].Value, action, out string selector, out string actualAction))
            return false;
        lines.Add(actualAction + " " + selector);
        return true;
    }

    private static bool ReadOperand(string raw, out string value, out bool quoted)
    {
        value = raw.Trim();
        quoted = false;
        if (value.Length == 0)
            return false;
        char opener = value[0];
        char closer = opener == '「' ? '」' : opener == '“' ? '”' : opener == '"' ? '"' : '\0';
        if (closer != '\0')
        {
            quoted = true;
            // The runtime trims operands. Reject literal edge spaces it would discard.
            if (value.Length < 3 || value.IndexOf(closer, 1) != value.Length - 1)
                return false;
            value = value.Substring(1, value.Length - 2);
            return value.Length == value.Trim().Length;
        }

        if (value.IndexOfAny(QuoteMarks) >= 0)
            return false;
        string check = ForChecks(value);
        return !Stop.IsMatch(check) && !EmbeddedCommand.IsMatch(check) && !SpeechQuestion.IsMatch(check);
    }

    private static string ForChecks(string value) => ChineseGap.Replace(value.Normalize(NormalizationForm.FormKC), "");

    private static bool ReadTarget(string raw, string verb, out string target, out string action)
    {
        target = "";
        action = verb;
        if (!ReadOperand(raw, out string label, out bool quoted))
            return false;
        string check = ForChecks(label);
        if (Runbook.IsRisk(check) || Sensitive.IsMatch(check) || Stop.IsMatch(check))
            return false;

        Match id = quoted ? Match.Empty : Id.Match(label);
        if (!id.Success && !quoted)
        {
            id = TypedId.Match(label);
            if (id.Success)
            {
                // The number means the displayed #ID, and the stated kind restricts the operation.
                if (id.Groups["button"].Success && action == "点击")
                    action = "按下";
                string expected = id.Groups["edit"].Success ? "输入" : id.Groups["button"].Success ? "按下" :
                    id.Groups["select"].Success ? "选择" : "切换";
                if (action != expected)
                    return false;
            }
        }
        if (id.Success)
        {
            if (!TryId(id, out int number) || number < 1)
                return false;
            target = "#" + number.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        bool literalLabel = quoted && (verb == "选择" || verb == "展开" || verb == "收起");
        if (!literalLabel && (check[0] == '#' || check[0] == '@') || label.IndexOfAny(ScriptQuotes) >= 0 ||
            !quoted && (UnclearTarget.IsMatch(check) || UnresolvedNumber.IsMatch(check) || Repetition.IsMatch(check)))
            return false;
        target = verb == "输入" || literalLabel ? "「" + label + "」" : label;
        return true;
    }

    // Only fold unquoted digit strings. Preserve leading zeros, short names, dates with units and free text.
    private static readonly Regex DigitSequence = Rule(@"[〇零一二三四五六七八九幺](?:\s*[〇零一二三四五六七八九幺]){3,31}");
    private static readonly Regex ProductVersion = Rule(@"(?<name>[a-z][a-z0-9.+-]{1,47})\s+(?<version>[二三四五六七八九]?十[一二三四五六七八九]?)");

    private static string SpokenDigits(string value)
    {
        if (DigitSequence.IsMatch(value))
        {
            var digits = new StringBuilder(32);
            foreach (char c in value)
            {
                if (char.IsWhiteSpace(c))
                    continue;
                int digit = c == '〇' ? 0 : c == '幺' ? 1 : "零一二三四五六七八九".IndexOf(c);
                digits.Append((char)('0' + digit));
            }
            return digits.ToString();
        }

        Match version = ProductVersion.Match(value);
        int number;
        if (version.Success && TryNumber(version.Groups["version"].Value, out number))
            return version.Groups["name"].Value + " " + number.ToString(CultureInfo.InvariantCulture);
        return value;
    }

    private static bool TryId(Match id, out int number)
    {
        if (!id.Groups["suffix"].Success)
            return TryNumber(id.Groups["id"].Value, out number);
        if (!TryNumber(id.Groups["digit"].Value, out number))
            return false;
        int digit = number % 10;
        string suffix = number % 100 >= 11 && number % 100 <= 13 ? "th" :
            digit == 1 ? "st" : digit == 2 ? "nd" : digit == 3 ? "rd" : "th";
        return suffix.Equals(id.Groups["suffix"].Value, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryNumber(string text, out int number)
    {
        string spelling = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        if (int.TryParse(spelling, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return true;
        number = Array.IndexOf(Cardinals, spelling);
        if (number < 0)
            number = Array.IndexOf(Ordinals, spelling);
        if (number > 0)
            return true;

        spelling = Space.Replace(spelling, "").Replace('〇', '零').Replace('两', '二');
        number = 0;
        if (spelling == "零")
            return true;
        int pending = 0, lastUnit = 100000;
        bool zero = false;
        foreach (char c in spelling)
        {
            int digit = "零一二三四五六七八九".IndexOf(c);
            if (digit >= 0)
            {
                if (pending != 0 || digit == 0 && (zero || number == 0))
                    return false;
                if (digit == 0)
                    zero = true;
                else
                    pending = digit;
                continue;
            }

            int unit = c == '十' ? 10 : c == '百' ? 100 : c == '千' ? 1000 : c == '万' ? 10000 : 0;
            if (unit == 0 || unit >= lastUnit || pending == 0 && (number != 0 || unit != 10) ||
                number != 0 && zero != (unit < lastUnit / 10))
                return false;
            number += unit * Math.Max(1, pending);
            pending = 0;
            zero = false;
            lastUnit = unit;
        }
        if (number == 0)
        {
            number = pending;
            return number > 0;
        }
        if (pending == 0 ? zero : zero != (lastUnit > 10))
            return false;
        number += pending;
        return true;
    }

    private static string PracticeResult(string value, List<string> lines)
    {
        const string prefix = "在 「目的地」 输入 ";
        int count = lines.Count;
        if (count >= 2 && (lines[count - 1] == "点击 查询" || lines[count - 1] == "按下 查询") &&
            lines[count - 2].StartsWith(prefix, StringComparison.Ordinal))
        {
            string destination = lines[count - 2].Substring(prefix.Length);
            if (value == "已查询" + destination)
                return "已查询 " + destination;
        }
        return value;
    }
}
