using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

// Matches one spoken guide request against supplied observations.
// The caller owns observation, confirmation, annotation history and all application actions.
internal static class LocalGuide
{
    public enum Intent
    {
        None, Locate, HelpFill, Mark, Box, Note, ClearMarks, Previous, Next, SuggestClick, SuggestFill, UndoMark
    }

    public enum Status
    {
        Unrecognized, Rejected, Parsed, GuideCommand, ObservationRequired, IncompleteObservation,
        NoMatch, Ambiguous, CandidatesOnly, ReferenceRequired, TargetChanged, Incompatible, NoPosition, Suggested
    }

    public enum Source
    {
        Control, Ocr
    }
    internal enum Operand
    {
        None, Name, Number, Recent
    }
    internal enum Role
    {
        Any, Button, Field, Text
    }

    public sealed class Request
    {
        public Intent Intent
        {
            get;
        }
        public Status Status
        {
            get;
        }
        internal readonly Operand Operand;
        internal readonly Role Role;
        internal readonly string Name, FullName;
        internal readonly int Id;

        internal Request(Status status, Intent intent = Intent.None, Operand operand = Operand.None,
            string name = null, string fullName = null, int id = 0, Role role = Role.Any)
        {
            Status = status;
            Intent = intent;
            Operand = operand;
            Name = name;
            FullName = fullName;
            Id = id;
            Role = role;
        }
    }

    public sealed class Result
    {
        public Intent Intent
        {
            get;
        }
        public Status Status
        {
            get;
        }
        public IReadOnlyList<Candidate> Candidates
        {
            get;
        }
        public Candidate Suggested
        {
            get;
        }

        internal Result(Intent intent, Status status, Candidate[] candidates = null, Candidate suggested = null)
        {
            Intent = intent;
            Status = status;
            Candidates = Array.AsReadOnly(candidates ?? Array.Empty<Candidate>());
            Suggested = suggested;
        }
    }

    public sealed class Candidate
    {
        public Source Source
        {
            get;
        }
        public int? ControlId
        {
            get;
        }
        public string Label
        {
            get;
        }
        public string ControlKind
        {
            get;
        }
        public Rect ScreenBounds
        {
            get;
        }
        public Rect ImageBounds
        {
            get;
        }

        internal readonly Observation Observation;
        internal readonly string SearchLabel, Rid, Op, NativeName, RichClass;
        internal readonly IntPtr Hwnd;
        internal readonly bool Direct;
        private readonly Native.RadioRoute radioRoute;
        internal readonly double? Minimum, Maximum, Position;

        internal Candidate(Observation observation, Item item)
        {
            Observation = observation;
            Source = Source.Control;
            ControlId = item.id;
            Label = item.name ?? "";
            ControlKind = item.kind;
            ScreenBounds = Usable(item.bounds) ? item.bounds : Rect.Empty;
            ImageBounds = observation.Project(ScreenBounds);
            // Toggle captions acquire [On] or [Off] in the list. Match the provider's name but keep
            // the full label when checking the identity and state of a previously selected item.
            SearchLabel = NormalizeLabel(item.op == "toggle" && !string.IsNullOrEmpty(item.nativeName)
                ? Desktop.Short(item.nativeName) : Label);
            Rid = item.rid;
            Op = item.op;
            NativeName = item.nativeName;
            RichClass = item.richClass;
            Hwnd = item.hwnd;
            Direct = item.direct;
            if (item.radio != null)
            {
                var radio = item.radio;
                radioRoute = new Native.RadioRoute(radio.H, radio.Parent, radio.Thread, radio.Id,
                    radio.Class, (IntPtr[])radio.Group.Clone());
            }
            Minimum = item.minimum;
            Maximum = item.maximum;
            Position = item.position;
        }

        internal Candidate(Observation observation, OcrLine line, Rect bounds)
        {
            Observation = observation;
            Source = Source.Ocr;
            Label = line.text;
            ScreenBounds = Rect.Empty;
            ImageBounds = bounds;
            SearchLabel = NormalizeLabel(Label);
        }

        internal bool Same(Candidate other)
        {
            if (other.Source != Source || other.Label != Label)
                return false;
            if (Source == Source.Ocr)
                return other.Observation.Token == Observation.Token && other.ImageBounds == ImageBounds;
            return other.ControlId == ControlId && other.Rid == Rid && other.ControlKind == ControlKind &&
                other.Op == Op && other.ScreenBounds == ScreenBounds && other.ImageBounds == ImageBounds &&
                other.NativeName == NativeName && other.RichClass == RichClass && other.Hwnd == Hwnd &&
                other.Direct == Direct && other.Minimum == Minimum && other.Maximum == Maximum &&
                other.Position == Position && Native.RadioRoute.Same(radioRoute, other.radioRoute);
        }
    }

    public sealed class Binding
    {
        internal readonly Candidate Confirmed;
        internal Binding(Candidate confirmed)
        {
            Confirmed = confirmed;
        }
    }

    public sealed class Observation
    {
        internal readonly string Token;
        internal readonly DateTime Created;
        internal readonly object Scope;
        internal readonly IntPtr Window;
        internal readonly int Pid, Width, Height;
        internal readonly long Start;
        internal readonly string Title, Exe;
        internal readonly Rect FrameBounds;
        internal readonly bool Classic, Incomplete;
        internal readonly IReadOnlyList<Candidate> Entries;
        readonly Dictionary<int, int> ids = new Dictionary<int, int>();
        readonly Dictionary<string, int> rids = new Dictionary<string, int>(StringComparer.Ordinal);

        internal Observation(Frame frame, object scope)
        {
            var view = frame?.View;
            var target = view?.target;
            Scope = scope;
            Token = view?.token;
            Created = view?.created ?? default(DateTime);
            Window = target?.H ?? IntPtr.Zero;
            Pid = target?.Pid ?? 0;
            Start = target?.Start ?? 0;
            Title = target?.Title;
            Exe = target?.Exe;
            Classic = view?.classic ?? false;
            Width = view?.image?.PixelWidth ?? 0;
            Height = view?.image?.PixelHeight ?? 0;
            FrameBounds = frame != null && Usable(frame.Bounds) ? frame.Bounds : Rect.Empty;

            var items = view?.items;
            var lines = frame?.Text;
            Incomplete = items == null || view.truncated || items.Count > Desktop.MaxItems ||
                (lines != null && lines.Length > 1024);
            var entries = new List<Candidate>();
            if (!Incomplete)
            {
                foreach (var item in items)
                {
                    if (item == null)
                    {
                        Incomplete = true;
                        break;
                    }
                    var candidate = new Candidate(this, item);
                    entries.Add(candidate);
                    Count(ids, item.id);
                    if (!string.IsNullOrWhiteSpace(item.rid))
                        Count(rids, item.rid);
                }
                if (lines != null)
                {
                    foreach (var line in lines)
                    {
                        if (line == null || string.IsNullOrWhiteSpace(line.text) || line.text.Length > 2048 ||
                            line.x < 0 || line.y < 0 || line.width <= 0 || line.height <= 0 ||
                            (long)line.x + line.width > Width || (long)line.y + line.height > Height)
                            continue;
                        entries.Add(new Candidate(this, line, new Rect(line.x, line.y, line.width, line.height)));
                    }
                }
            }
            Entries = entries.AsReadOnly();
        }

        static void Count<T>(Dictionary<T, int> counts, T key)
        {
            counts.TryGetValue(key, out int value);
            counts[key] = value + 1;
        }

        internal bool Unique(Candidate item)
        {
            if (item.Source == Source.Ocr)
                return Entries.Count(other => item.Same(other)) == 1;
            var id = item.ControlId.GetValueOrDefault();
            return id > 0 && ids[id] == 1 && !string.IsNullOrWhiteSpace(item.Rid) && rids[item.Rid] == 1;
        }

        internal Rect Project(Rect bounds)
        {
            if (bounds.IsEmpty || FrameBounds.IsEmpty || Width <= 0 || Height <= 0)
                return Rect.Empty;
            var visible = Rect.Intersect(FrameBounds, bounds);
            if (!Usable(visible))
                return Rect.Empty;
            double x = Width / FrameBounds.Width, y = Height / FrameBounds.Height;
            var pixels = new Rect((visible.X - FrameBounds.X) * x, (visible.Y - FrameBounds.Y) * y,
                visible.Width * x, visible.Height * y);
            return Usable(pixels) ? pixels : Rect.Empty;
        }

        internal bool Current(DateTime utcNow) =>
            Scope != null && !string.IsNullOrWhiteSpace(Token) && Window != IntPtr.Zero && Pid > 0 && Start > 0 &&
            Created.Kind == DateTimeKind.Utc && utcNow.Kind == DateTimeKind.Utc &&
            utcNow >= Created && utcNow - Created < TimeSpan.FromMinutes(2);

        internal bool SameWindow(Observation earlier) =>
            ReferenceEquals(Scope, earlier.Scope) && Window == earlier.Window && Pid == earlier.Pid &&
            Start == earlier.Start && Title == earlier.Title && Exe == earlier.Exe && Classic == earlier.Classic &&
            FrameBounds == earlier.FrameBounds && Width == earlier.Width && Height == earlier.Height &&
            Created >= earlier.Created;
    }

    private const int MaxTranscript = 240, MaxName = 120;
    private const string Referent = @"它|这个|这一个|这里|这处|it|this(?: one)?|here";
    private const string Name = @"(?<name>.+?)";
    private const string OptionalName = @"(?:\s*" + Name + ")?";
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(40);

    private static Regex Pattern(string body) => new Regex(body,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, MatchTimeout);

    private static Regex Rule(string body) => Pattern(@"\A(?:" + body + @")\z");

    private static readonly (Intent Intent, Regex Rule)[] Rules =
    {
        (Intent.ClearMarks, Rule(@"清除(?:全部|所有)?标记|清空标记|clear (?:all |the )?(?:marks|annotations)")),
        (Intent.Previous, Rule(@"上(?:一)?处|previous(?: (?:spot|mark|annotation))?")),
        (Intent.Next, Rule(@"下(?:一)?处|next(?: (?:spot|mark|annotation))?")),
        (Intent.UndoMark, Rule(@"撤回(?:上一个标记|上一笔)?|撤销标记|undo(?: (?:the )?(?:last )?(?:mark|annotation))?")),
        (Intent.SuggestClick, Rule(@"(?:改成(?:帮我)?|帮我)?(?:点一下|点击|点)(?<name>" + Referent + @")|" +
            @"(?:(?:change (?:it|that) to|actually) )?(?:click|tap) (?<name>" + Referent + ")")),
        (Intent.SuggestFill, Rule(@"(?:改成(?:帮我)?|帮我)?(?:填一下|填写|填)(?<name>" + Referent + @")|" +
            @"(?:fill(?: in)?|type into) (?<name>" + Referent + @")(?: in)?")),
        (Intent.HelpFill, Rule(@"(?:这里)?(?:要)?怎么(?:填写|填|输入)\s*" + Name + @"|" +
            Name + @"(?:这里)?怎么(?:填写|填|输入)|(?:how|where) (?:do|can|should) i (?:fill(?: in)?|enter) " + Name)),
        (Intent.Mark, Rule(@"(?:帮我)?(?:标记|标一下)" + OptionalName + @"|mark(?: " + Name + ")?")),
        (Intent.Box, Rule(@"(?:帮我)?(?:给\s*" + Name + @"\s*画(?:一?个)?框|画(?:一?个)?框" + OptionalName + @")|" +
            @"(?:draw a box|box)(?: (?:around )?" + Name + ")?")),
        (Intent.Note, Rule(@"(?:帮我)?(?:给\s*" + Name + @"\s*贴(?:一?张|个)?便签|贴(?:一?张|个)?便签)|" +
            @"(?:add|attach|place) (?:a )?(?:sticky )?note(?: (?:on |to )?" + Name + ")?")),
        (Intent.Locate, Rule(@"(?:帮我)?(?:指(?:一下|出)|找(?:一下|找)?)\s*" + Name + @"(?:\s*(?:在(?:哪儿|哪里|哪)|的位置))?|" +
            @"(?:帮我看看)?\s*" + Name + @"\s*在(?:哪儿|哪里|哪)|" +
            @"show me where " + Name + @" is|(?:where (?:is|can i find) |where['’]s |point out |locate |show me )" + Name))
    };

    private static readonly Regex Lead = Pattern(@"\A(?:(?:请问|请)\s*|please )");
    private static readonly Regex Space = Pattern(@"\s+");
    private static readonly Regex HanSpace = Pattern(@"(?<=[\u3400-\u9fff]) (?=[\u3400-\u9fff])");
    private static readonly Regex Recent = Rule(Referent);
    private static readonly Regex Number = Rule(@"(?:#|井号|编号|number |hash )\s*(?<id>[0-9]{1,10}|" +
        @"[一二两三四五六七八九]?十[一二三四五六七八九]?|[一二两三四五六七八九]|one|two|three|four|five|six|seven|eight|nine|ten)");
    private static readonly string[] Cardinals = { "", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten" };
    private static readonly Regex ButtonSuffix = Pattern(@"(?:\s*按钮| button)\z");
    private static readonly Regex FieldSuffix = Pattern(@"(?:\s*(?:输入框|文本框|字段)| (?:input(?: field)?|text box|field))\z");
    private static readonly Regex TextPrefix = Pattern(@"\A(?:文字\s*|ocr(?: text)? |text )");
    private static readonly Regex Article = Pattern(@"\Athe ");
    private static readonly Regex GuideWords = Pattern(
        @"指一下|指出|找(?:一下|找)|在哪|怎么(?:填|输入)|标记|标一下|画(?:一?个)?框|贴(?:一?张|个)?便签|上一处|下一处|撤回|撤销标记|改成|" +
        @"(?:填(?:一下|写)?|点(?:一下|击)?)(?:这|它|那)|" +
        @"\b(?:where|how (?:do|can|should) i fill|point out|locate|show me|mark|draw a box|box|sticky note|add a note|" +
        @"clear (?:the |all )?(?:marks|annotations)|previous|next|undo|(?:click|tap|fill(?: in)?|type into) (?:it|this|that|here|there))\b");
    private static readonly Regex NegativeOrMultiple = Pattern(
        @"不|别|勿|没|或|还是|和|及|与|跟|再|并|同时|然后|接着|之前|之后|而且|两(?:个|处)|多个|所有|全部|" +
        @"如果|要是|假如|除非|可能|点击|点一下|单击|双击|按下|撤回|标记|贴便签|画框|" +
        @"(?:按钮|输入框|文本框|字段)(?=\S)|" +
        @"\b(?:no|not|without|never|neither|nor|don't|don’t|cannot|can't|can’t|won't|won’t|stop|cancel|unless|maybe|" +
        @"if|and|or|both|all|either|then|also|instead|another|plus|except|before|after|respectively)\b|" +
        @"[&/|+.,，、;；:：!?！？。#@]");
    private static readonly Regex Unclear = Pattern(
        @"\A(?:#|@|编号|井号|第[0-9零〇一二两三四五六七八九十百])|\A[0-9]+(?:[ x×]+[0-9]+)*\z|" +
        @"\A(?:这个|这一个|这个?地方|这处|这里|那个|那一个|那里|那处|它们?|他们?|她们?|其余|其他|" +
        @"[上下](?:一)?[个处]|上面|下面|[左右](?:边|侧|[上下]角)|中间|前面|后面|刚才|同一个|最后|第一个|哪个|哪一个)|" +
        @"\A(?:it|they|them|these|those|here|there|this|that|which|next|prior|previous|last|first|left|right|above|below|same|other|button|field|input)\b");
    private static readonly char[] Quotes = { '"', '「', '」', '“', '”' };
    private static readonly char[] EndMarks = { '.', '。', '?', '!', '！', '？' };

    public static Request Parse(string transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript))
            return new Request(Status.Unrecognized);
        if (transcript.Length > MaxTranscript || !ValidCharacters(transcript))
            return new Request(Status.Rejected);
        try
        {
            string normalized = Fold(transcript);
            string words = Lead.Replace(normalized.TrimEnd(EndMarks).TrimEnd(), "", 1);
            bool question = normalized.EndsWith("?", StringComparison.Ordinal);
            foreach (var rule in Rules)
            {
                var match = rule.Rule.Match(words);
                if (!match.Success)
                    continue;
                if (question && rule.Intent != Intent.Locate && rule.Intent != Intent.HelpFill)
                    return new Request(Status.Rejected);
                var operand = match.Groups["name"];
                if (operand.Success)
                    return ParseOperand(rule.Intent, operand.Value.Trim());
                if (rule.Intent == Intent.Mark || rule.Intent == Intent.Box || rule.Intent == Intent.Note)
                    return new Request(Status.Parsed, rule.Intent, Operand.Recent);
                return new Request(Status.Parsed, rule.Intent);
            }
            return new Request(GuideWords.IsMatch(words) ? Status.Rejected : Status.Unrecognized);
        }
        catch (ArgumentException) { return new Request(Status.Rejected); }
        catch (RegexMatchTimeoutException) { return new Request(Status.Rejected); }
    }

    private static Request ParseOperand(Intent intent, string value)
    {
        if (Recent.IsMatch(value))
            return new Request(Status.Parsed, intent, Operand.Recent);
        var number = Number.Match(value);
        if (number.Success)
        {
            int id = ReadNumber(number.Groups["id"].Value);
            return id > 0 ? new Request(Status.Parsed, intent, Operand.Number, id: id) : new Request(Status.Rejected);
        }

        string full = Article.Replace(value, "");
        if (full.Length == 0 || full.Length > MaxName)
            return new Request(Status.Rejected);
        var role = Role.Any;
        string name = full;
        // A fully quoted label is literal. A type outside the quotes qualifies the label.
        if (TextPrefix.IsMatch(name))
        {
            name = TextPrefix.Replace(name, "").Trim();
            full = name;
            role = Role.Text;
        }
        else if (ButtonSuffix.IsMatch(name))
        {
            name = ButtonSuffix.Replace(name, "").Trim();
            role = Role.Button;
        }
        else if (FieldSuffix.IsMatch(name))
        {
            name = FieldSuffix.Replace(name, "").Trim();
            role = Role.Field;
        }

        bool quoted = name.Length > 2 && (name[0] == '"' && name[name.Length - 1] == '"' ||
            name[0] == '「' && name[name.Length - 1] == '」' || name[0] == '“' && name[name.Length - 1] == '”');
        if (quoted)
        {
            name = name.Substring(1, name.Length - 2).Trim();
            full = name;
        }
        if (name.Length == 0 || name.IndexOfAny(Quotes) >= 0 || !quoted &&
            (NegativeOrMultiple.IsMatch(name) || Unclear.IsMatch(name)))
            return new Request(Status.Rejected);
        return new Request(Status.Parsed, intent, Operand.Name, name, full, role: role);
    }

    private static bool ValidCharacters(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) ||
                char.IsLowSurrogate(c))
                return false;
            var category = CharUnicodeInfo.GetUnicodeCategory(value, i);
            if (category == UnicodeCategory.Format || category == UnicodeCategory.LineSeparator ||
                category == UnicodeCategory.ParagraphSeparator || category == UnicodeCategory.Control && c != '\t')
                return false;
            if (char.IsHighSurrogate(c))
                i++;
        }
        return true;
    }

    private static int ReadNumber(string words)
    {
        if (int.TryParse(words, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
            return id;
        int cardinal = Array.FindIndex(Cardinals, word => string.Equals(word, words, StringComparison.OrdinalIgnoreCase));
        if (cardinal > 0)
            return cardinal;
        const string digits = "零一二三四五六七八九";
        words = words.Replace('两', '二');
        int ten = words.IndexOf('十');
        if (ten < 0)
            return words.Length == 1 ? digits.IndexOf(words[0]) : -1;
        int tens = ten == 0 ? 1 : digits.IndexOf(words[0]);
        return tens * 10 + (ten + 1 == words.Length ? 0 : digits.IndexOf(words[ten + 1]));
    }

    private static string Fold(string value) =>
        HanSpace.Replace(Space.Replace(value.Normalize(NormalizationForm.FormKC).Trim(), " "), "");

    private static string NormalizeLabel(string label)
    {
        try
        {
            return label.Length <= 2048 && ValidCharacters(label) ? Fold(label) : "";
        }
        catch (ArgumentException) { return ""; }
        catch (RegexMatchTimeoutException) { return ""; }
    }

    private static bool Usable(Rect rect) => !rect.IsEmpty && rect.Width > 0 && rect.Height > 0 &&
        Finite(rect.X) && Finite(rect.Y) && Finite(rect.Right) && Finite(rect.Bottom);

    private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    // Use one scope object per selected window and guide conversation. Supply Frame on its owning
    // thread or publish a frozen image and stable collections before taking the snapshot.
    public static Observation Capture(Frame frame, object scope) => new Observation(frame, scope);

    public static Result Resolve(Request request, Observation current, DateTime utcNow,
        Binding recent = null, Observation numberedIn = null)
    {
        if (request == null)
            return new Result(Intent.None, Status.Unrecognized);
        var intent = request.Intent;
        if (request.Status != Status.Parsed)
            return new Result(intent, request.Status);
        if (request.Operand == Operand.None)
            return new Result(intent, Status.GuideCommand);
        if (current == null || !current.Current(utcNow))
            return new Result(intent, Status.ObservationRequired);
        if (current.Incomplete)
            return new Result(intent, Status.IncompleteObservation);

        if (request.Operand == Operand.Recent)
        {
            if (recent == null)
                return new Result(intent, Status.ReferenceRequired);
            var candidate = MatchConfirmed(current, recent.Confirmed, utcNow);
            return candidate == null ? new Result(intent, Status.TargetChanged) : Suggest(intent, current, candidate);
        }

        if (request.Operand == Operand.Number)
        {
            if (numberedIn == null || !numberedIn.Current(utcNow))
                return new Result(intent, Status.ObservationRequired);
            if (numberedIn.Incomplete)
                return new Result(intent, Status.IncompleteObservation);
            if (!current.SameWindow(numberedIn))
                return new Result(intent, Status.TargetChanged);
            var numbered = numberedIn.Entries.Where(c => c.ControlId == request.Id).ToArray();
            if (numbered.Length == 0)
                return new Result(intent, Status.NoMatch);
            if (numbered.Length != 1)
                return new Result(intent, Status.Ambiguous);
            var candidate = MatchConfirmed(current, numbered[0], utcNow);
            return candidate == null ? new Result(intent, Status.TargetChanged) : Suggest(intent, current, candidate);
        }

        var candidates = current.Entries.Where(c => Fits(request, c)).ToArray();
        var exact = candidates.Where(c => EqualLabel(c.SearchLabel, request.Name) ||
            EqualLabel(c.SearchLabel, request.FullName)).ToArray();
        if (exact.Length == 1)
            return Suggest(intent, current, exact[0]);
        if (exact.Length > 1)
            return new Result(intent, Status.Ambiguous, exact);
        var partial = candidates.Where(c => c.SearchLabel.IndexOf(request.Name, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        return new Result(intent, partial.Length == 0 ? Status.NoMatch :
            partial.Length == 1 ? Status.CandidatesOnly : Status.Ambiguous, partial);
    }

    private static bool EqualLabel(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Fits(Request request, Candidate candidate)
    {
        if (!Compatible(request.Intent, candidate))
            return false;
        switch (request.Role)
        {
            case Role.Button:
                return candidate.Source == Source.Control && candidate.ControlKind == "Button";
            case Role.Field:
                return candidate.Source == Source.Control &&
                (candidate.ControlKind == "Edit" || candidate.ControlKind == "Document" && candidate.RichClass != null);
            case Role.Text:
                return candidate.Source == Source.Ocr || candidate.ControlKind == "Text";
            default:
                return true;
        }
    }

    private static bool Compatible(Intent intent, Candidate candidate)
    {
        switch (intent)
        {
            case Intent.HelpFill:
            case Intent.SuggestFill:
                return candidate.Source == Source.Control && candidate.Op == "set";
            case Intent.SuggestClick:
                return candidate.Source == Source.Control && candidate.Op == "press";
            default:
                return true;
        }
    }

    private static bool HasPosition(Candidate candidate) =>
        candidate.Source == Source.Control ? !candidate.ScreenBounds.IsEmpty : !candidate.ImageBounds.IsEmpty;

    private static Result Suggest(Intent intent, Observation current, Candidate candidate)
    {
        if (!Compatible(intent, candidate))
            return new Result(intent, Status.Incompatible);
        if (!current.Unique(candidate))
            return new Result(intent, Status.Ambiguous, new[] { candidate });
        if (!HasPosition(candidate))
            return new Result(intent, Status.NoPosition, new[] { candidate });
        return new Result(intent, Status.Suggested, new[] { candidate }, candidate);
    }

    private static Candidate MatchConfirmed(Observation current, Candidate earlier, DateTime utcNow)
    {
        var origin = earlier.Observation;
        if (current == null || !current.Current(utcNow) || current.Incomplete ||
            !origin.Current(utcNow) || origin.Incomplete || !current.SameWindow(origin) || !origin.Unique(earlier))
            return null;
        var matches = current.Entries.Where(earlier.Same).Take(2).ToArray();
        return matches.Length == 1 && current.Unique(matches[0]) ? matches[0] : null;
    }

    // Call only on explicit confirmation in the guide UI. Do not bind an unconfirmed suggestion.
    public static Binding Confirm(Observation current, Candidate chosen, DateTime utcNow)
    {
        var verified = chosen == null ? null : MatchConfirmed(current, chosen, utcNow);
        return verified != null && HasPosition(verified) ? new Binding(verified) : null;
    }

    // Navigation and existing annotations may use this before showing a historical target.
    public static Candidate Revalidate(Observation current, Binding binding, DateTime utcNow) =>
        binding == null ? null : MatchConfirmed(current, binding.Confirmed, utcNow);
}
