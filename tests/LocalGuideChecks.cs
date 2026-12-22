using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Guide = LocalGuide;

internal static class LocalGuideChecks
{
    private static readonly DateTime Now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Rect WindowBounds = new Rect(-500, 30, 400, 200);
    private static readonly BitmapSource Image = MakeImage();
    private static int checks;

    [STAThread]
    private static int Main()
    {
        try
        {
            ParseRequests();
            RefuseUnsafePhrases();
            Locate();
            NumberedTargets();
            RecentTargets();
            RefuseChanges();
            OcrAndPosition();
            ObservationValidity();
            SharedReads();
            Console.WriteLine("LocalGuideChecks 通过 " + checks + " 项检查。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
        checks++;
    }

    private static void ParseRequests()
    {
        (string Words, Guide.Intent Intent)[] cases =
        {
            ("帮我指一下查询按钮在哪", Guide.Intent.Locate),
            ("请 帮 我 指 一 下 查 询 按 钮 在 哪？", Guide.Intent.Locate),
            ("请问查询按钮在哪儿？", Guide.Intent.Locate),
            ("文字「换乘提醒」在哪儿", Guide.Intent.Locate),
            ("这里怎么填目的地", Guide.Intent.HelpFill),
            ("目的地怎么填写？", Guide.Intent.HelpFill),
            ("标记 #3", Guide.Intent.Mark),
            ("标记＃００３！", Guide.Intent.Mark),
            ("标记井 号 三", Guide.Intent.Mark),
            ("标记编号二十三", Guide.Intent.Mark),
            ("画框", Guide.Intent.Box),
            ("画一个框", Guide.Intent.Box),
            ("给 #3 画个框", Guide.Intent.Box),
            ("贴便签", Guide.Intent.Note),
            ("给「查询和返回」按钮贴张便签", Guide.Intent.Note),
            ("清除标记", Guide.Intent.ClearMarks),
            ("上一处", Guide.Intent.Previous),
            ("下一处", Guide.Intent.Next),
            ("改成帮我点它", Guide.Intent.SuggestClick),
            ("填这个", Guide.Intent.SuggestFill),
            ("撤回", Guide.Intent.UndoMark),
            ("Where is the Query button?", Guide.Intent.Locate),
            ("Where's the Query button?", Guide.Intent.Locate),
            ("Show me where the Query button is.", Guide.Intent.Locate),
            ("Please point out the Destination input field.", Guide.Intent.Locate),
            ("Where do I fill in Destination?", Guide.Intent.HelpFill),
            ("Mark number three", Guide.Intent.Mark),
            ("Draw a box around #3", Guide.Intent.Box),
            ("Add a sticky note to it", Guide.Intent.Note),
            ("Clear all marks", Guide.Intent.ClearMarks),
            ("Previous annotation", Guide.Intent.Previous),
            ("Next spot", Guide.Intent.Next),
            ("Change that to click it", Guide.Intent.SuggestClick),
            ("Fill this in", Guide.Intent.SuggestFill),
            ("Undo the last mark", Guide.Intent.UndoMark)
        };
        foreach (var entry in cases)
        {
            var parsed = Guide.Parse(entry.Words);
            Check(parsed.Status == Guide.Status.Parsed && parsed.Intent == entry.Intent, "Parse: " + entry.Words);
        }

        foreach (var command in new[] { "清除标记", "上一处", "下一处", "撤回" })
        {
            var result = Guide.Resolve(Guide.Parse(command), null, Now);
            Check(result.Status == Guide.Status.GuideCommand && result.Suggested == null &&
                result.Candidates.Count == 0, "Guide command: " + command);
        }
    }

    private static void RefuseUnsafePhrases()
    {
        var scope = new object();
        var current = Guide.Capture(Fixture(), scope);
        var binding = Guide.Confirm(current, Resolve("标记 #3", current, numberedIn: current).Suggested, Now);
        string[] rejected =
        {
            "不要标记 #3", "别画框", "不要撤回", "别点它", "查询按钮不是在哪", "查询不在按钮在哪",
            "不要帮我指一下查询按钮在哪", "标记 #3，不，#4", "标记 #3 再标记 #4", "标记 #3 #4",
            "标记 #3、#4", "标记查询和返回", "查询或返回按钮在哪", "标记全部按钮", "标记查询按钮再点击",
            "查询按钮 返回按钮在哪", "给那个按钮画框", "标记右边的按钮", "标记左上角按钮", "标记上一处",
            "标记第三个", "标记 #0", "标记 #-1", "标记 #2147483648",
            "标记 #3 上方", "标记 @12,34", "标记 120 240", "标记＃三或四", "标记编号十十",
            "撤回？", "清除标记 #3", "填这个 上海", "贴便签 输入上海", "填这个\n点它", "标记 \u202e#3",
            "标记 \ud800#3", "标记 \u2028#3", "标记「查询」「返回」", "标记“查询」",
            "Don't mark #3", "Don’t click it", "Mark #3 or #4", "Mark Query and Back", "Mark Query / Back",
            "Mark Query + Back", "Click it, then mark #3", "Mark #3 if it is a button", "Point out the right button",
            "Click it?", "Where is the Query button and the Back button?", "Mark the other button",
            "Mark " + new string('x', 240)
        };
        foreach (var words in rejected)
        {
            var result = Resolve(words, current, binding, current);
            Check(result.Status == Guide.Status.Rejected &&
                result.Suggested == null && result.Candidates.Count == 0, "Refuse: " + words);
        }
        foreach (var words in new[] { null, "", "普通听写内容", "点击查询", "click Query", "type Shanghai", "undo user edits" })
        {
            var result = Resolve(words, current, binding, current);
            Check(result.Status != Guide.Status.Suggested && result.Status != Guide.Status.GuideCommand,
                "No action-like fallback: " + words);
        }
    }

    private static void Locate()
    {
        var scope = new object();
        var frame = Fixture();
        var current = Guide.Capture(frame, scope);
        Expect("帮我指一下查询按钮在哪", current, Guide.Status.Suggested, 3);
        Expect("这里怎么填目的地", current, Guide.Status.Suggested, 4);
        Expect("Show me where the Query button is", current, Guide.Status.Suggested, 5);
        Expect("Where do I fill in Destination?", current, Guide.Status.Suggested, 6);
        Expect("where is the ＱＵＥＲＹ button?", current, Guide.Status.Suggested, 5);
        Expect("定位不存在", current, Guide.Status.Unrecognized);
        Expect("不在此处的按钮在哪", current, Guide.Status.Rejected);
        Expect("收藏按钮在哪", current, Guide.Status.NoMatch);
        Expect("怎么填查询", current, Guide.Status.NoMatch);
        Expect("请输入部", current, Guide.Status.Unrecognized);

        var partial = Resolve("指出目的", current);
        Check(partial.Status == Guide.Status.CandidatesOnly && partial.Suggested == null &&
            partial.Candidates.Single().ControlId == 4, "Partial match needs explicit confirmation");
        Check(Guide.Confirm(current, partial.Candidates[0], Now) != null, "Explicitly chosen partial match can bind");

        frame.View.items.Add(Control(11, "查询", "Button", "press"));
        var duplicates = Guide.Capture(frame, scope);
        var ambiguous = Resolve("查询按钮在哪", duplicates);
        Check(ambiguous.Status == Guide.Status.Ambiguous && ambiguous.Suggested == null &&
            ambiguous.Candidates.Select(x => x.ControlId).SequenceEqual(new int?[] { 3, 11 }), "Duplicate names");
        var explicitChoice = Guide.Confirm(duplicates, ambiguous.Candidates[1], Now);
        Expect("改成帮我点它", duplicates, Guide.Status.Suggested, 11, explicitChoice);

        frame.View.items.Add(Control(12, "查询和返回", "Button", "press"));
        var label = Guide.Capture(frame, scope);
        Expect("帮我指一下「查询和返回」按钮在哪", label, Guide.Status.Suggested, 12);
        Expect("帮我指一下查询和返回按钮在哪", label, Guide.Status.Rejected);
        frame.View.items.Add(Control(13, "它", "Text", ""));
        frame.View.items.Add(Control(14, "#3", "Text", ""));
        label = Guide.Capture(frame, scope);
        Expect("标记「它」", label, Guide.Status.Suggested, 13);
        Expect("标记「#3」", label, Guide.Status.Suggested, 14);
        Expect("标记它", label, Guide.Status.ReferenceRequired);
    }

    private static void NumberedTargets()
    {
        var scope = new object();
        var shown = Guide.Capture(Fixture(), scope);
        var frame = Fixture();
        frame.View.items.Add(Control(23, "乘车人", "Text", ""));
        var fresh = Guide.Capture(frame, scope);
        Expect("标记 #3", fresh, Guide.Status.ObservationRequired);
        Expect("标记 #99", fresh, Guide.Status.NoMatch, numberedIn: shown);
        Expect("标记 #23", fresh, Guide.Status.NoMatch, numberedIn: shown);
        Expect("标记编号二十三", fresh, Guide.Status.Suggested, 23, numberedIn: fresh);
        Expect("标记＃００３", fresh, Guide.Status.Suggested, 3, numberedIn: shown);
        Expect("Mark number THREE", fresh, Guide.Status.Suggested, 3, numberedIn: shown);
        Expect("给 #3 画个框", fresh, Guide.Status.Suggested, 3, numberedIn: shown);
        frame.View.items[0].rid += "-replacement";
        Expect("标记 #3", Guide.Capture(frame, scope), Guide.Status.TargetChanged, numberedIn: shown);
        frame.View.items.Add(Control(3, "另一项", "Button", "press"));
        var duplicateId = Guide.Capture(frame, scope);
        Expect("标记 #3", duplicateId, Guide.Status.Ambiguous, numberedIn: duplicateId);
        Expect("标记 #3", Guide.Capture(Fixture(), new object()), Guide.Status.TargetChanged, numberedIn: shown);
    }

    private static void RecentTargets()
    {
        var scope = new object();
        var current = Guide.Capture(Fixture(), scope);
        var query = Resolve("查询按钮在哪", current).Suggested;
        var field = Resolve("这里怎么填目的地", current).Suggested;
        foreach (var words in new[] { "画框", "贴便签", "改成帮我点它", "填这个", "它在哪" })
            Expect(words, current, Guide.Status.ReferenceRequired);
        var queryBinding = Guide.Confirm(current, query, Now);
        var editBinding = Guide.Confirm(current, field, Now);
        var fresh = Guide.Capture(Fixture(), scope);
        Expect("画框", fresh, Guide.Status.Suggested, 3, queryBinding);
        Expect("贴便签", fresh, Guide.Status.Suggested, 3, queryBinding);
        Expect("改成帮我点它", fresh, Guide.Status.Suggested, 3, queryBinding);
        Expect("填这个", fresh, Guide.Status.Incompatible, recent: queryBinding);
        Expect("改成帮我点它", fresh, Guide.Status.Incompatible, recent: editBinding);
        Expect("填这个", fresh, Guide.Status.Suggested, 4, editBinding);
        Expect("click it", fresh, Guide.Status.Suggested, 3, queryBinding);
        Expect("fill this", fresh, Guide.Status.Suggested, 4, editBinding);
        Check(Guide.Revalidate(fresh, editBinding, Now)?.ControlId == 4, "Navigation revalidation");
    }

    private static void RefuseChanges()
    {
        var scope = new object();
        var frame = Fixture();
        var current = Guide.Capture(frame, scope);
        var chosen = Resolve("查询按钮在哪", current).Suggested;
        var binding = Guide.Confirm(current, chosen, Now);
        Action<Frame>[] changes =
        {
            f => f.View.target.H = new IntPtr(84),
            f => f.View.target.Pid++,
            f => f.View.target.Start++,
            f => f.View.target.Title += "新页",
            f => f.View.target.Exe += ".fixture",
            f => f.Bounds.Offset(1, 0),
            f => f.Bounds.Width++,
            f => f.View.classic = true,
            f => f.View.items[0].name = "返回",
            f => f.View.items[0].nativeName = "查询：已更新",
            f => f.View.items[0].rid = "replacement",
            f => f.View.items[0].id = 8,
            f => f.View.items[0].kind = "Hyperlink",
            f => f.View.items[0].op = "",
            f => f.View.items[0].direct = true,
            f => f.View.items[0].hwnd = new IntPtr(19),
            f => f.View.items[0].bounds.Offset(1, 0),
            f => f.View.items[0].bounds = Rect.Empty,
            f => f.View.items.RemoveAt(0),
            f => f.View.items[1].rid = f.View.items[0].rid,
            f => f.View.items[1].id = f.View.items[0].id
        };
        foreach (var change in changes)
        {
            var modified = Fixture();
            change(modified);
            var fresh = Guide.Capture(modified, scope);
            Expect("改成帮我点它", fresh, Guide.Status.TargetChanged, recent: binding);
            Check(Guide.Confirm(fresh, chosen, Now) == null && Guide.Revalidate(fresh, binding, Now) == null,
                "Changed window or item must refuse confirmation and navigation");
        }
        frame.View.items[0].name = "已变更的模型";
        frame.View.target.Title = "已更换的模型";
        frame.Text[0].text = "内容改动";
        Expect("改成帮我点它", current, Guide.Status.Suggested, 3, binding);
        Expect("文字「换乘提醒」在哪", current, Guide.Status.Suggested);
        Expect("改成帮我点它", Guide.Capture(Fixture(), new object()), Guide.Status.TargetChanged, recent: binding);
    }

    private static void OcrAndPosition()
    {
        var scope = new object();
        var frame = Fixture();
        var current = Guide.Capture(frame, scope);
        var result = Resolve("文字换乘提醒在哪", current);
        var line = result.Suggested;
        Check(line != null && line.Source == Guide.Source.Ocr && !line.ControlId.HasValue &&
            line.ImageBounds == new Rect(20, 50, 42, 13) && line.ScreenBounds.IsEmpty, "OCR pixel coordinates");
        var query = Resolve("查询按钮在哪", current).Suggested;
        Check(query.ScreenBounds == new Rect(-490, 50, 80, 20) &&
            query.ImageBounds == new Rect(5, 10, 40, 10), "Screen vs. projected pixel coordinates");
        var ocrBinding = Guide.Confirm(current, line, Now);
        Expect("贴便签", current, Guide.Status.Suggested, recent: ocrBinding);
        Expect("改成帮我点它", current, Guide.Status.Incompatible, recent: ocrBinding);
        Expect("填这个", current, Guide.Status.Incompatible, recent: ocrBinding);
        Expect("画框", Guide.Capture(Fixture(), scope), Guide.Status.TargetChanged, recent: ocrBinding);

        frame.Text[0].x++;
        Expect("画框", Guide.Capture(frame, scope), Guide.Status.TargetChanged, recent: ocrBinding);
        frame.Text[0].width = int.MaxValue;
        Expect("文字换乘提醒在哪", Guide.Capture(frame, scope), Guide.Status.NoMatch);

        frame.Text = new[] { new OcrLine { text = "查询", x = 150, y = 70, width = 20, height = 10 } };
        var ambiguous = Guide.Capture(frame, scope);
        Expect("查询在哪", ambiguous, Guide.Status.Ambiguous);
        Expect("查询按钮在哪", ambiguous, Guide.Status.Suggested, 3);
        Expect("文字查询在哪", ambiguous, Guide.Status.Suggested);
        frame.View.items[0].bounds = Rect.Empty;
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.NoPosition);
        frame.View.image = null;
        var controlsOnly = Guide.Capture(frame, scope);
        Expect("文字查询在哪", controlsOnly, Guide.Status.NoMatch);
        Expect("这里怎么填目的地", controlsOnly, Guide.Status.Suggested, 4);
    }

    private static void ObservationValidity()
    {
        var scope = new object();
        Expect("画框", null, Guide.Status.ObservationRequired);
        Expect("查询按钮在哪", Guide.Capture(null, scope), Guide.Status.ObservationRequired);
        Expect("查询按钮在哪", Guide.Capture(Fixture(), null), Guide.Status.ObservationRequired);
        var frame = Fixture();
        frame.View.truncated = true;
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.IncompleteObservation);
        frame.View.truncated = false;
        frame.View.items.Add(null);
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.IncompleteObservation);
        frame.View.items.RemoveAt(frame.View.items.Count - 1);
        frame.Text = new OcrLine[1025];
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.IncompleteObservation);
        frame.Text = Array.Empty<OcrLine>();
        frame.View.items[0].rid = "";
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.Ambiguous);
        frame.View.items[0].rid = frame.View.items[1].rid;
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.Ambiguous);
        frame.View.created = Now.AddMinutes(-2);
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.ObservationRequired);
        frame.View.created = Now.AddSeconds(1);
        Expect("查询按钮在哪", Guide.Capture(frame, scope), Guide.Status.ObservationRequired);

        var early = Guide.Capture(Fixture(), scope);
        var binding = Guide.Confirm(early, Resolve("查询按钮在哪", early).Suggested, Now);
        var latest = Fixture();
        latest.View.created = Now.AddMinutes(2);
        var fresh = Guide.Capture(latest, scope);
        var expired = Guide.Resolve(Guide.Parse("画框"), fresh, Now.AddMinutes(2), binding);
        Check(expired.Status == Guide.Status.TargetChanged, "Expired reference cannot refresh itself");
        var earlier = Fixture();
        earlier.View.created = Now.AddSeconds(-2);
        Expect("画框", Guide.Capture(earlier, scope), Guide.Status.TargetChanged, recent: binding);
    }

    private static void SharedReads()
    {
        var scope = new object();
        var current = Guide.Capture(Fixture(), scope);
        var query = Guide.Confirm(current, Resolve("查询按钮在哪", current).Suggested, Now);
        var edit = Guide.Confirm(current, Resolve("这里怎么填目的地", current).Suggested, Now);
        var clock = Stopwatch.StartNew();
        Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2 },
            () => Repeat("改成帮我点它", current, query, 3),
            () => Repeat("填这个", current, edit, 4));
        Console.WriteLine("自建数据的 2000 次并发解析与定位用时 " + clock.ElapsedMilliseconds + " 毫秒。");
        Check(true, "Independent bindings with shared immutable observation");
    }

    private static void Repeat(string words, Guide.Observation observation, Guide.Binding binding, int expected)
    {
        for (int i = 0; i < 1000; i++)
            if (Resolve(words, observation, binding).Suggested?.ControlId != expected)
                throw new InvalidOperationException("Concurrent reference crossed lanes: " + words);
    }

    private static Guide.Result Resolve(string words, Guide.Observation current, Guide.Binding recent = null,
        Guide.Observation numberedIn = null) => Guide.Resolve(Guide.Parse(words), current, Now, recent, numberedIn);

    private static void Expect(string words, Guide.Observation current, Guide.Status status, int? id = null,
        Guide.Binding recent = null, Guide.Observation numberedIn = null)
    {
        var result = Resolve(words, current, recent, numberedIn);
        Check(result.Status == status &&
            (status == Guide.Status.Suggested ? result.Suggested?.ControlId == id && result.Suggested != null :
                result.Suggested == null), words + " expected " + status + ", got " + result.Status);
    }

    private static Frame Fixture() => new Frame
    {
        View = new View
        {
            target = new Target { H = new IntPtr(83), Pid = 21, Start = 12345, Title = "测试页面", Exe = "fixture.exe" },
            created = Now,
            image = Image,
            items = new List<Item>
            {
                Control(3, "查询", "Button", "press"),
                Control(4, "目的地", "Edit", "set"),
                Control(5, "Query", "Button", "press"),
                Control(6, "Destination", "Edit", "set")
            }
        },
        Bounds = WindowBounds,
        Text = new[] { new OcrLine { text = "换乘提醒", x = 20, y = 50, width = 42, height = 13 } }
    };

    private static Item Control(int id, string name, string kind, string operation) => new Item
    {
        id = id,
        name = name,
        nativeName = name,
        kind = kind,
        op = operation,
        rid = "fixture-control-" + id,
        bounds = new Rect(-490, 20 + id * 10, 80, 20)
    };

    private static BitmapSource MakeImage()
    {
        var image = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Gray8, null, new byte[200 * 100], 200);
        image.Freeze();
        return image;
    }
}
