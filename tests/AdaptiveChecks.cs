using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Map = System.Collections.Generic.Dictionary<string, object>;

static class AdaptiveChecks
{
    const string ViewReply = "{\"op\":\"view\",\"id\":0,\"text\":\"\"}";
    const string PointReply = "{\"op\":\"point\",\"id\":0,\"text\":\"click @1,1\"}";
    const string TaskText = "根据窗口画面告诉我图例的颜色。";
    static int assertions;

    [STAThread]
    public static int Main()
    {
        try
        {
            Run().GetAwaiter().GetResult();
            Console.WriteLine("自适应窗口读取检查通过，共 {0} 项断言。", assertions);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static async Task Run()
    {
        var pixels = BitmapSource.Create(3, 2, 96, 96, PixelFormats.Bgr24, null, new byte[18], 9);
        pixels.Freeze();
        var controls = Observe(4);
        var visual = Observe(9, pixels);

        var instructed = Runbook.ExplicitSteps("点击查询");
        var button = controls.items[0];
        button.hwnd = new IntPtr(4);
        button.nativeName = button.name;
        var press = new Step { op = "press", id = button.id };
        Check(Runbook.RoutineCandidate(button, press, "点击查询") &&
            Runbook.SameAsRequested(controls, instructed, 0, button, press), "常规操作要求明确匹配用户指令。");
        Check(!Runbook.SameAsRequested(controls, Runbook.ExplicitSteps("点击筛选"), 0, button, press),
            "常规授权不覆盖其他控件。");

        var injected = Json.Codec().Deserialize<ModelOptions>("{\"CanRequestView\":true}");
        Check(!injected.CanRequestView, "序列化输入不能打开内部权限。");
        foreach (bool responses in new[] { false, true })
        {
            var options = Options(true, responses);
            var step = await Exchange(controls, options, ViewReply, request =>
            {
                Check(request.Policy.Contains(ViewReply), "首轮说明如何请求画面。");
                Check(request.Window["picture"] == null && Equals(request.Window["ocr"], "") &&
                    request.Parts.Length == 1, "首轮只发送控件。");
            });
            Check(step.op == "view" && step.id == 0 && step.text == "", "有效请求只返回读取步骤。");

            options.CanRequestView = false;
            options.AllowPoint = true;
            step = await Exchange(visual, options, PointReply, request =>
            {
                Check(!request.Policy.Contains(ViewReply), "画面轮不再提供读取请求。");
                Check(request.Parts.Length == 2 && Equals(Obj(request.Window["picture"])["point_allowed"], true) &&
                    Equals(request.Window["ocr"], "图例为蓝色"), "画面轮带图像、识别文字和落点能力。");
                Check(Equals(request.Window["token"], visual.token) &&
                    Equals(Obj(((object[])request.Window["items"])[0])["id"], 9), "画面轮仅发布当前观察的编号。");
            }, "图例为蓝色");
            Check(step.op == "point", "可提出本轮允许的画面操作。");
            await Reject(() => Exchange(visual, options, ViewReply), "回复无效");
            await Reject(() => Exchange(visual, options, "{\"op\":\"press\",\"id\":4,\"text\":\"\"}"), "不匹配");
        }

        await Reject(() => Exchange(controls, Options(false), ViewReply, request =>
            Check(!request.Policy.Contains(ViewReply), "旧接口不声明读取请求。")), "回复无效");
        await Reject(() => Exchange(controls, Options(true), PointReply), "未授权画面操作");
        var enabled = Options(true);
        foreach (string invalid in new[]
        {
            "{\"op\":\"view\",\"id\":0}",
            "{\"op\":\"view\",\"id\":0,\"text\":null}",
            "{\"op\":\"view\",\"id\":0,\"text\":\" \"}",
            "{\"op\":\"view\",\"id\":1,\"text\":\"\"}",
            "{\"op\":\"view\",\"id\":\"0\",\"text\":\"\"}",
            "{\"op\":\"view\",\"id\":0,\"text\":\"\",\"path\":\"fixture\"}",
            "{\"op\":\"view\",\"id\":0,\"text\":\"\",\"id\":0}",
            "{\"op\":\"view\",\"id\":0,\"text\":\"\",\"token\":\"旧观察\"}",
            "[" + ViewReply + "]"
        })
            await Reject(() => Exchange(controls, enabled, invalid), "回复无效");
        string currentToken = Json.Dump(new { op = "view", id = 0, text = "", token = controls.token });
        Check((await Exchange(controls, enabled, currentToken)).op == "view", "可附带本轮观察令牌。");
        await Reject(() => Exchange(visual, enabled, ViewReply), "回复无效");
        await Reject(() => Exchange(controls, enabled, ViewReply, ocr: "识别样本"), "回复无效");
        enabled.ReferentId = 4;
        await Reject(() => Exchange(controls, enabled, ViewReply), "回复无效");
        enabled.ReferentId = 0;
        var sensitive = Observe(4);
        sensitive.items[0].name = "fixture@example.invalid";
        await Reject(() => Exchange(sensitive, enabled, ViewReply, request =>
            Check(!request.Policy.Contains(ViewReply), "当前控件含需遮蔽的内容时不请求画面。")), "回复无效");
        enabled.AllowPoint = true;
        await Reject(() => Exchange(visual, enabled, PointReply, request =>
            Check(request.Window["picture"] == null && request.Parts.Length == 1,
                "视觉文字触发敏感内容遮蔽时不附带画面。"), "fixture@example.invalid"), "未授权画面操作");

        enabled.GuideOnly = true;
        Check((await Exchange(controls, enabled, ViewReply, request =>
            Check(request.Policy.Contains("read-only guidance"), "引导保留只读要求。"))).op == "view",
            "引导可请求新的观察。");
        var guide = await Exchange(visual, enabled, "{\"op\":\"guide\",\"id\":9,\"text\":\"请查看这里。\"}");
        Check(guide.op == "guide" && guide.id == 9, "引导使用画面轮的控件编号。");

        using var stop = new CancellationTokenSource();
        try
        {
            await Exchange(controls, enabled, ViewReply, _ => stop.Cancel(), ct: stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Check(true, "读取请求返回前取消。");
            return;
        }
        throw new Exception("取消后仍返回了读取请求。");
    }

    static View Observe(int id, BitmapSource pixels = null)
    {
        return new View
        {
            target = new Target { Title = "模拟窗口" },
            image = pixels,
            items = { new Item { id = id, name = "查询", kind = "Button", op = "press", direct = true, rid = "fixture" } }
        };
    }

    static ModelOptions Options(bool canRequestView, bool responses = false) => new ModelOptions
    {
        Url = "https://model.example.invalid/v1/" + (responses ? "responses" : "chat/completions"),
        Model = "fixture",
        Responses = responses,
        CanRequestView = canRequestView
    };

    static async Task<Step> Exchange(View view, ModelOptions options, string reply,
        Action<Request> inspect = null, string ocr = null, CancellationToken ct = default)
    {
        using var http = new HttpClient(new ModelStub(options.Responses, reply, inspect));
        return await Planner.Next(TaskText, view, new List<string>(), ct, options, ocr, http, TimeSpan.FromSeconds(5));
    }

    sealed class Request
    {
        internal readonly string Policy;
        internal readonly object[] Parts;
        internal readonly Map Window;

        internal Request(string json, bool responses)
        {
            var body = Obj(Json.Codec().DeserializeObject(json));
            var messages = ((object[])body[responses ? "input" : "messages"]).Select(Obj).ToArray();
            Policy = (string)(responses ? body["instructions"] : messages[0]["content"]);
            Parts = (object[])messages.Last()["content"];
            var payload = Obj(Json.Codec().DeserializeObject((string)Obj(Parts[0])["text"]));
            Window = Obj(payload["window"]);
        }
    }

    sealed class ModelStub : HttpMessageHandler
    {
        readonly bool responses;
        readonly string reply;
        readonly Action<Request> inspect;

        internal ModelStub(bool responses, string reply, Action<Request> inspect)
        {
            this.responses = responses;
            this.reply = reply;
            this.inspect = inspect;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            inspect?.Invoke(new Request(await request.Content.ReadAsStringAsync(), responses));
            var body = responses ? Json.Dump(new { output_text = reply }) :
                Json.Dump(new { choices = new[] { new { message = new { content = reply } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    static Map Obj(object obj) => (Map)obj;

    static async Task Reject(Func<Task> exchange, string message)
    {
        try { await exchange(); }
        catch (InvalidOperationException error) when (error.Message.Contains(message))
        {
            Check(true, "拒绝不合规则的模型请求。");
            return;
        }
        throw new Exception("模型请求应被拒绝。" + message);
    }

    static void Check(bool ok, string explanation)
    {
        if (!ok)
            throw new Exception(explanation);
        assertions++;
    }
}
