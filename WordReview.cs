using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

sealed partial class PanelUI
{
    sealed class DraftReview
    {
        internal readonly TextBox Editor;
        internal readonly string Original, Script;
        internal readonly bool NeedsFormatting;
        readonly int offset;
        internal LocalReviewRow Selected;
        internal bool PriorActions;

        internal DraftReview(TextBox editor, string script)
        {
            Editor = editor;
            Original = editor.Text;
            Script = script;
            NeedsFormatting = script != Original.Trim();
            offset = NeedsFormatting ? 0 : Original.Length - Original.TrimStart().Length;
        }

        // 既有填写语法把值放在行末。定位后还要核对该段与待填写的值完全一致。
        internal int StartOf(LocalReviewRow row) => offset + row.DraftEnd - row.Value.Length;

        internal bool CanSelect(LocalReviewRow row)
        {
            string draft = NeedsFormatting ? Script : Original;
            int start = StartOf(row);
            return start >= 0 && start + row.Value.Length <= draft.Length &&
                string.CompareOrdinal(draft, start, row.Value, 0, row.Value.Length) == 0;
        }
    }

    void ReturnToDraft(DraftReview draft)
    {
        var editor = draft.Editor;
        var window = Window.GetWindow(editor);
        string receipt = draft.PriorActions ? "请先核对已执行的步骤，再决定是否重新运行。" : "";
        if (window?.IsVisible != true || editor.IsReadOnly || editor.Text != draft.Original)
        {
            Status("已取消待确认的操作。请在原输入框核对草稿。" + receipt);
            return;
        }
        if (draft.NeedsFormatting)
        {
            // 此入口明确要求整理后修改。以一次编辑保留原话的撤销入口。
            editor.BeginChange();
            try
            {
                editor.SelectAll();
                editor.SelectedText = draft.Script;
            }
            finally { editor.EndChange(); }
        }
        if (!practiceOnly)
            window.Activate();
        editor.Focus();
        int start = draft.StartOf(draft.Selected);
        editor.Select(start, draft.Selected.Value.Length);
        editor.BringIntoView();
        int line = editor.GetLineIndexFromCharacterIndex(start);
        if (line >= 0)
            editor.ScrollToLine(line);
        Status("已取消待确认的操作，并选中草稿里的填写值。" + receipt);
    }

    void ShowLocalReview(Review review, DraftReview draft, System.Action<LocalReviewRow> edit)
    {
        Line("请逐项核对目标和填写值。听写可能出现同音字或漏字，请留意前导零、大小写和金额单位。");
        if (review.PriorActions)
            Line("前面的操作已执行。修改当前值后，请先核对已执行的步骤。");
        foreach (var row in review.LocalRows)
        {
            string heading = "第 " + row.Number + " 步　" + row.Heading;
            if (row.Value == null)
            {
                Line(heading, true);
                continue;
            }

            var card = new Border
            {
                Margin = new Thickness(0, 6, 0, 4),
                Padding = new Thickness(12, 10, 12, 10),
                BorderThickness = new Thickness(3, 0, 0, 0)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Paper");
            card.SetResourceReference(Border.BorderBrushProperty, "Signal");
            var content = new StackPanel();
            card.Child = content;
            var label = ReviewLabel(heading);
            label.FontWeight = FontWeights.SemiBold;
            content.Children.Add(label);

            int[] elements = StringInfo.ParseCombiningCharacters(row.Value);
            content.Children.Add(ReviewLabel(ValueCount(row.Value, elements)));
            if (draft?.CanSelect(row) == true)
            {
                var button = new Button
                {
                    Name = "EditReviewValue",
                    Content = draft.NeedsFormatting ? "整理为指令并修改此值" : "修改此值",
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 3, 0, 7),
                    Padding = new Thickness(10, 5, 10, 5),
                    ToolTip = "取消待确认的操作，回到草稿并选中此值"
                };
                AutomationProperties.SetName(button, UiText.Format("{0}，第 {1} 步", button.Content, row.Number));
                button.Click += (s, e) => edit(row);
                content.Children.Add(button);
            }
            var value = ReviewLabel(row.Value);
            value.Name = "ReviewValue";
            value.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI, Segoe UI");
            value.FontSize = 19;
            value.LineHeight = 27;
            value.Padding = new Thickness(8, 5, 8, 5);
            value.SetResourceReference(TextBlock.BackgroundProperty, "Surface");
            content.Children.Add(value);

            var detail = ReviewLabel("");
            detail.Name = "ReviewCharacters";
            var characters = new Expander { Header = "逐字核对", Content = detail, Margin = new Thickness(0, 5, 0, 0) };
            AutomationProperties.SetName(characters, UiText.Format("逐字核对，第 {0} 步", row.Number));
            characters.Expanded += (s, e) =>
            {
                if (detail.Text.Length == 0)
                    detail.Text = CharacterGuide(row.Value, elements);
            };
            content.Children.Add(characters);
            Body.Children.Add(card);
        }
    }

    static TextBlock ReviewLabel(string text) => new TextBlock
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 24,
        FlowDirection = FlowDirection.LeftToRight
    };

    static string ValueCount(string value, int[] elements)
    {
        const string spokenDigits = "零〇一二三四五六七八九幺两壹贰叁肆伍陆柒捌玖";
        int digits = 0, chinese = 0;
        foreach (int index in elements)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(value, index) == UnicodeCategory.DecimalDigitNumber)
                digits++;
            if (spokenDigits.IndexOf(value[index]) >= 0)
                chinese++;
        }
        return "填写值　·　" + elements.Length + " 个字符" +
            (digits > 0 ? "　·　数字 " + digits + " 位" : "") +
            (chinese > 0 ? "　·　中文数码字 " + chinese + " 个" : "");
    }

    static string CharacterGuide(string value, int[] elements)
    {
        var text = new StringBuilder();
        for (int i = 0; i < elements.Length; i++)
        {
            int start = elements[i];
            int end = i + 1 < elements.Length ? elements[i + 1] : value.Length;
            string element = value.Substring(start, end - start);
            char first = element[0];
            string name = element;
            if (first == ' ')
                name = "空格";
            else if (first == '\u3000')
                name = "全角空格";
            else if (first == '\t')
                name = "制表符";
            else if (first >= 'A' && first <= 'Z')
                name = "大写 " + element;
            else if (first >= 'a' && first <= 'z')
                name = "小写 " + element;
            else if (first >= '０' && first <= '９')
                name = "全角 " + element;
            else if (char.IsWhiteSpace(first) || char.IsControl(first) || char.GetUnicodeCategory(first) == UnicodeCategory.Format)
                name = "U+" + ((int)first).ToString("X4", CultureInfo.InvariantCulture);
            if (i > 0)
                text.Append('　');
            text.Append(i + 1).Append(' ').Append(name);
        }
        return text.ToString();
    }
}
