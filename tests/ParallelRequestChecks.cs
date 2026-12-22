using System;
using System.Linq;

static class ParallelRequestChecks
{
    static int checks,errors;
    static void Check(bool ok,string label)
    {
        checks++;
        if (ok) return;
        errors++;
        Console.Error.WriteLine("FAIL " + label);
    }
    static void Split(string original,bool background,params string[] parts)
    {
        string[] result = ParallelRequest.Split(original,out bool bg);
        Check(result != null && result.SequenceEqual(parts) && bg == background,
            original + " => " + (result == null ? "null" : string.Join(" | ", result) + ", bg=" + bg));
    }
    static int Main()
    {
        const string a = "在记事本里写周报";
        const string b = "在浏览器中查天气";
        const string c = "打开计算器";
        const string d = "在表格中查总数";
        Split(a+"，同时"+b,false,a,b);
        Split(a+"同时"+b,false,a,b);
        Split("请同时完成这两件事："+a+"，"+b,false,a,b);
        Split("帮我并行处理以下三项任务："+a+"；"+b+"\n"+d,false,a,b,d);
        Split("一边"+a+"，一边"+b,false,a,b);
        Split(a+"，另外再"+b+"，同时"+d,false,a,b,d);
        Split("同时"+a+"，后台"+b,false,a,"后台"+b);
        Split("在后台同时"+a+"，"+b,true,a,b);
        Split("不要打扰我，同时"+a+"；"+d,true,a,d);
        Split("请在后台并行处理这两个任务："+a+"；"+b,true,a,b);
        Split("同时在后台完成这两件事："+a+"，"+b,true,a,b);
        Split("后台"+a+"，同时在前台"+d,false,"后台"+a,"在前台"+d);
        Split(a+"，同时后台"+b,false,a,"后台"+b);
        Split("同时"+c+"，"+b,false,c,b);
        Split("In parallel: Open Calculator; use Word to draft notes",false,"Open Calculator","use Word to draft notes");
        Split("In Word enter “meanwhile open Calculator”, meanwhile in Edge search for air",false,
            "In Word enter “meanwhile open Calculator”","in Edge search for air");
        Split("In the background, simultaneously: in Word type “test”; in Edge look up air",true,
            "in Word type “test”","in Edge look up air");
        foreach (string q in new[]{"“”","「」","『』","‘’","\"\"","''","（）","()","【】","[]","《》","\x60\x60"})
        {
            var first = "在记事本里写" + q[0] + "不要，同时打开微信" + q[1];
            Split(first+"，同时"+b,false,first,b);
            Check(ParallelRequest.Split(first) == null,"quoted: " + first);
        }
        foreach (var s in new[] { a,b,c,"",null,"同时"+a, "同时进度如何？",
            "不要同时"+a+"，"+b,a+"，不要同时"+b,"只预览"+a+"，同时"+b,
            "如果"+a+"，同时"+b,"翻译："+a+"，同时"+b,"在文档中输入以下内容："+a+"，同时"+b,
            "在文档里原样输入这句话，"+a+"，同时"+b,"在文档里输入："+a+"，同时"+b,
            a+"，然后"+b,a+"，同时把这整句话输入到记事本",a+"，同时"+b+"，不对，改到计算器",
            "在文档里写“"+a+"，同时"+b,a+"”，同时"+b,"在文档里写\u0060"+a+"，同时"+b,
            a+"，同时清楚一些",a+"，"+b,"Do not open notepad, meanwhile open Calculator",
            "In Word type the following text: Open Edge, meanwhile open Calculator",
            new string('“',22) + a + "，同时" + b + new string('”',22),
            new string('在',8100) + a + "，同时" + b })
            Check(ParallelRequest.Split(s) == null,"must remain a single message: "+(s?.Substring(0,Math.Min(s.Length,90)) ?? "<null>"));
        Check(!ForegroundTurn.BackgroundRequested(a) && ForegroundTurn.BackgroundRequested("后台"+b),"per-window execution mode");
        Check(!ForegroundTurn.BackgroundRequested("在记事本输入“后台处理”"),"quoted execution mode");
        foreach (var s in new[]{"同时"+a,"再来一个任务","顺便"+b,"另外"+a,"Also open Calculator","Meanwhile open Calculator"})
            Check(ParallelRequest.Also(s),"missing addition "+s);
        foreach (var s in new[]{"我不需要同时操作","不要同时"+a,"如何同时"+b,"不对，换到别的窗口",null,""})
            Check(!ParallelRequest.Also(s),"unexpected addition "+s);
        // The caller rejects the entire list if capacity is exceeded. Do not
        // truncate the request or execute the first six without the seventh.
        var seven = Enumerable.Range(1,7).Select(n => "在文档"+n+"里查标题").ToArray();
        Split("同时"+string.Join("；",seven),false,seven);
        Console.WriteLine("ParallelRequestChecks {0}/{1}",checks-errors,checks);
        return errors == 0 ? 0 : 1;
    }
}
