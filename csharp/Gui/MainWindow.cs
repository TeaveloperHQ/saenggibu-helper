using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Saenggibu;

namespace Gui;

public class RowVm
{
    public string Num { get; set; } = "";
    public string Name { get; set; } = "";
    public string Content { get; set; } = "";
    // 사용자 추가 열(열 삽입) — 열 id로 값 보관/편집(엑셀식)
    public Dictionary<string, string> Extra { get; set; } = new();
    public string this[string key]
    {
        get => Extra.TryGetValue(key, out var v) ? v : "";
        set => Extra[key] = value ?? "";
    }
}

/// <summary>학습 후보 한 줄(셀 하나) — 목록에서 체크한 것만 학습한다.</summary>
public class CandVm
{
    public bool Sel { get; set; } = true;
    public string AreaKey { get; set; } = "";
    public string AreaTitle { get; set; } = "";
    public string Source { get; set; } = "";
    public string Text { get; set; } = "";
}

// 시트 되돌리기(Ctrl+Z) 스냅샷 — RowVm 참조를 유지해 행 높이(참조 키) 보존
internal sealed record SheetSnap(List<(RowVm vm, string num, string name, string content, Dictionary<string, string> extra)> Rows,
    List<(string id, string label)> Ext, string NumLabel, string NameLabel, string ContentLabel);

/// <summary>생기부 도우미 — 파이썬 완성본 UI를 따른 데스크톱 앱.</summary>
public class MainWindow : Window
{
    private static readonly string[] TonePresets = { "기본", "간결하게", "구체적 사례 중심", "따뜻한 어조", "성장·변화 강조" };
    private static readonly string[] LengthPresets = { "보통(3~4문장)", "짧게(1~2문장)", "자세히(5문장 이상)" };

    private LlamaEngine? _engine;
    private KiwiNative? _kiwi;
    private readonly string _dataDir, _modelsDir;
    private readonly Settings _settings;
    private readonly Glossary _glossary;
    private readonly MemoryStore _store;
    private TextBlock? _learnStatus;

    private static Bitmap? Asset(string name)
    { try { return new Bitmap(AssetLoader.Open(new Uri($"avares://Gui/Assets/{name}"))); } catch { return null; } }

    public MainWindow()
    {
        _dataDir = DataDir();
        _modelsDir = Path.Combine(_dataDir, "models");
        Directory.CreateDirectory(_modelsDir);
        _settings = new Settings(_dataDir);
        _glossary = new Glossary(_dataDir);
        _store = new MemoryStore(Path.Combine(_dataDir, "memory.sqlite3"));
        var seed = Environment.GetEnvironmentVariable("SGB_SEED");
        if (string.IsNullOrEmpty(seed)) { var b = Path.Combine(AppDir, "seed_corpus.jsonl"); if (File.Exists(b)) seed = b; }   // exe 옆 동봉
        if (!string.IsNullOrEmpty(seed) && File.Exists(seed)) try { _store.LoadSeedCorpus(seed); } catch { }
        // 메모 도구가 여기서 메인 앱을 띄울 수 있게 실행 파일 경로를 남긴다(개발 실행 dotnet.exe는 제외)
        if (Environment.ProcessPath is { } mainExe && mainExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && !Path.GetFileNameWithoutExtension(mainExe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            try { _settings.Set("main_exe_path", mainExe); } catch { }

        // 메인 exe에 동봉된 메모 도구를 꺼내고(새 빌드면 교체) → 자동시작 등록 + 트레이 실행. 파일 쓰기가 있어 백그라운드로
        if (!_settings.Get<bool>("memo_removed"))   // 메모 탭에서 '제거'했으면 다시 깔지 않는다
            Task.Run(() => { try { Autostart.InstallEmbeddedMemo(typeof(MainWindow).Assembly); } catch { } Autostart.EnsureMemoInstalled(); });

        Title = "생기부 도우미";
        Width = 1000; Height = 800;
        MinWidth = 900; MinHeight = 640;   // 시트 툴바(대상 열 | 버튼 5개)가 한 줄에 들어가는 최소 폭
        FontFamily = new FontFamily(AppFontFamily);   // 한글 sans 강제(궁서체 폴백 방지)
        var ic = Asset("appicon.png"); if (ic != null) Icon = new WindowIcon(ic);
        ApplyStyles();

        var header = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#4f46e5"), 0), new GradientStop(Color.Parse("#7c3aed"), 0.5), new GradientStop(Color.Parse("#06b6d4"), 1) },
            },
            Padding = new Thickness(18, 10),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = {
                new Image { Width = 34, Height = 34, Source = Asset("brandmark.png") },
                new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = {
                    new TextBlock { Text = "생기부 도우미", FontSize = 17, FontWeight = FontWeight.Bold, Foreground = Brushes.White },
                    new TextBlock { Text = "교사용 오프라인 생기부 작성 · 완전 오프라인", FontSize = 11, Foreground = Brushes.White, Opacity = 0.85 } } } } },
        };

        var tabs = new TabControl { Margin = new Thickness(6, 4, 6, 6) };
        tabs.Items.Add(new TabItem { Header = IconText("edit", "생성 모드"), Content = BuildGenerate() });
        tabs.Items.Add(new TabItem { Header = IconText("book", "학습 모드"), Content = BuildLearn() });
        tabs.Items.Add(new TabItem { Header = IconText("clipboard", "메모"), Content = BuildMemo() });
        tabs.Items.Add(new TabItem { Header = IconText("steps", "과정 안내"), Content = BuildProcess() });
        Content = new DockPanel { Children = { Docked(header, Dock.Top), tabs } };
    }

    private static Control Docked(Control c, Dock d) { DockPanel.SetDock(c, d); return c; }

    // 앱 기본 글씨체 — 한글이 시스템 serif(궁서체)로 폴백되지 않도록 sans 스택 명시.
    private const string AppFontFamily = "Malgun Gothic, Noto Sans CJK KR, Inter, sans-serif";
    // 헤더가 NoWrap로 안 잘리도록 하는 열 최소 너비 — 추정 대신 실제 텍스트 폭을 측정.
    private static readonly Typeface _hdrFace = new(new FontFamily(AppFontFamily), FontStyle.Normal, FontWeight.SemiBold);
    private static double HdrMin(string? label)
    {
        string s = (label ?? "").Trim();
        if (s.Length == 0) return 48;
        try
        {
            var ft = new FormattedText(s, System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, _hdrFace, 15.0, Brushes.Black);
            return Math.Max(40, ft.Width + 18);   // 측정폭 + 패딩(3×2)·구분선 여유 (정렬 아이콘 칸은 TrimHeaderChrome이 제거)
        }
        catch { return Math.Max(40, s.Length * 17 + 18); }
    }

    // Fluent DataGrid 헤더 템플릿은 정렬 아이콘 칸(MinWidth 32)을 항상 예약 → 정렬 끈 시트에선 빈 여백이 라벨을 가림. 제거.
    private static void TrimHeaderChrome(DataGridColumnHeader h)
    {
        foreach (var g in h.GetVisualDescendants().OfType<Grid>())
            foreach (var cd in g.ColumnDefinitions)
                if (cd.Width.IsAuto && cd.MinWidth > 0) cd.MinWidth = 0;
        foreach (var p in h.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()) p.IsVisible = false;   // 정렬 아이콘
    }

    // 학습 예시의 키워드 = 문장 속 명사(형태소 분석). '키워드→문장' 생성 예시·BM25 검색에 그대로 쓰임. 분석기 없으면 빈 값.
    private string LearnKeywords(string sentence)
    {
        try
        {
            EnsureKiwi();
            var nouns = _kiwi!.Tokenize(sentence).Where(t => (t.tag == "NNG" || t.tag == "NNP") && t.form.Length >= 2)
                .Select(t => t.form).Distinct().Take(8);
            return string.Join(", ", nouns);
        }
        catch { return ""; }
    }

    // 영역 탭별 열 라벨 별칭(엑셀 머리글에 흔히 쓰는 줄임말) — 생성 대상 열 자동 선택용
    private static readonly Dictionary<string, string[]> AreaAliases = new()
    {
        ["seteuk"] = new[] { "세부능력및특기사항", "세부능력", "특기사항", "세특" },
        ["haengteuk"] = new[] { "행동특성및종합의견", "행동특성", "종합의견", "행특", "행발" },
        ["jayul"] = new[] { "자율활동", "자율" },
        ["dongari"] = new[] { "동아리활동", "동아리" },
        ["bongsa"] = new[] { "봉사활동", "봉사" },
        ["jinro"] = new[] { "진로활동", "진로" },
    };
    // 열 라벨이 영역 탭 이름에 얼마나 가까운지(0=무관). 완전 일치 > 별칭 포함(긴 별칭 우선) > 글자쌍 유사도.
    private static double AreaNameScore(AreaSpec area, string label)
    {
        static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());
        static HashSet<string> Bigrams(string s) => Enumerable.Range(0, Math.Max(0, s.Length - 1)).Select(i => s.Substring(i, 2)).ToHashSet();
        string l = Norm(label), t = Norm(area.Title);
        if (l.Length == 0) return 0;
        if (l == t) return 100;
        double best = 0;
        if (AreaAliases.TryGetValue(area.Key, out var al))
            foreach (var a in al) if (l.Contains(a)) best = Math.Max(best, 10 + a.Length);
        if (best > 0) return best;
        // 별칭에 없는 표기 대비. 임계 0.5 — '봉사활동'↔'진로활동'처럼 '활동'만 겹치는 경우(0.33)는 무관 처리
        var bl = Bigrams(l); var bt = Bigrams(t);
        if (bl.Count == 0 || bt.Count == 0) return 0;
        double dice = 2.0 * bl.Count(bt.Contains) / (bl.Count + bt.Count);
        return dice >= 0.5 ? dice * 10 : 0;
    }

    // 예/아니오 확인 대화상자(모달). true=확인, false=취소.
    private async Task<bool> ConfirmAsync(string title, string message, string okText, string cancelText)
    {
        var tcs = new TaskCompletionSource<bool>();
        var ok = new Button { Content = okText, Background = Brush.Parse("#4f46e5"), Foreground = Brushes.White, MinWidth = 120 };
        var cancel = new Button { Content = cancelText, MinWidth = 80 };
        var dlg = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18), Spacing = 14,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
                },
            },
        };
        ok.Click += (_, _) => { tcs.TrySetResult(true); dlg.Close(); };
        cancel.Click += (_, _) => { tcs.TrySetResult(false); dlg.Close(); };
        dlg.Closed += (_, _) => tcs.TrySetResult(false);
        await dlg.ShowDialog(this);
        return await tcs.Task;
    }

    /// <summary>표를 엑셀이 알아보는 TSV 로 — 탭·줄바꿈·따옴표가 든 칸은 큰따옴표로 감싸고 안의 "는 "" 로.
    /// (ParseClipboardTable 의 반대 방향)</summary>
    internal static string ToClipboardTable(IEnumerable<IEnumerable<string>> rows) =>
        string.Join("\r\n", rows.Select(r => string.Join("\t", r.Select(c =>
        {
            c ??= "";
            return c.IndexOfAny(new[] { '\t', '\n', '\r', '"' }) >= 0 ? "\"" + c.Replace("\"", "\"\"") + "\"" : c;
        }))));

    /// <summary>엑셀·스프레드시트에서 복사한 표(TSV) 파싱 — 칸은 탭, 행은 줄바꿈으로 나누되
    /// 큰따옴표로 감싼 칸 안의 줄바꿈·탭은 내용으로 본다(엑셀이 그렇게 복사한다. "" = 따옴표 한 개).
    /// 예전: 따옴표를 무시하고 줄바꿈마다 행을 나눠, 여러 줄짜리 칸 하나가 여러 행으로 흩어졌음.</summary>
    internal static List<List<string>> ParseClipboardTable(string text)
    {
        var table = new List<List<string>>();
        var row = new List<string>();
        var cell = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c != '"') { cell.Append(c); continue; }
                if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }   // "" → "
                else quoted = false;
                continue;
            }
            if (c == '"' && cell.Length == 0) { quoted = true; }                            // 칸 맨 앞의 따옴표만 묶음 시작
            else if (c == '\t') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;           // CRLF 는 한 번만
                row.Add(cell.ToString()); cell.Clear();
                table.Add(row); row = new List<string>();
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); table.Add(row); }  // 마지막 줄바꿈 뒤 빈 행은 버림
        return table;
    }

    // 엑셀처럼 Alt+Enter = 칸 안에서 줄바꿈. Enter 는 그대로(셀 편집 종료 / 입력칸 줄바꿈).
    // 터널 단계에서 처리 — 그리드가 Enter 를 먼저 받아 편집을 끝내 버리지 않게.
    private static void EnableAltEnterNewline(TextBox tb) =>
        tb.AddHandler(InputElement.KeyDownEvent, (object? _, KeyEventArgs e) =>
        {
            if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
            string t = tb.Text ?? "";
            int caret = Math.Clamp(tb.CaretIndex, 0, t.Length);
            tb.Text = t[..caret] + "\n" + t[caret..];
            tb.CaretIndex = caret + 1;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

    // 아이콘 + 텍스트(파이썬 버튼/탭 아이콘과 동일한 SVG 라인 아이콘)
    private static Control IconText(string icon, string text, double size = 16, string color = SgbIcon.Accent) =>
        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children = { SgbIcon.Make(icon, size, color), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } };

    // 인라인 이름 입력 팝업(엑셀식 탭/열 이름 변경·추가)
    private void ShowPrompt(Control anchor, string initial, string title, Action<string> onOk)
    {
        var tb = new TextBox { Text = initial, Width = 180 };
        var ok = new Button { Content = "확인", IsDefault = true };
        var fly = new Flyout { Content = new StackPanel { Spacing = 6, Margin = new Thickness(4), Children = { new TextBlock { Text = title }, tb, ok } } };
        void Commit() { var v = (tb.Text ?? "").Trim(); fly.Hide(); if (v.Length > 0) onOk(v); }
        ok.Click += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Commit(); };
        fly.ShowAt(anchor);
        Dispatcher.UIThread.Post(() => { tb.SelectAll(); tb.Focus(); });
    }

    private void ApplyStyles()
    {
        Style St(Func<Selector?, Selector> sel, params (Avalonia.AvaloniaProperty p, object? v)[] setters)
        {
            var s = new Style(sel);
            foreach (var (p, v) in setters) s.Setters.Add(new Setter(p, v));
            return s;
        }
        const double H = 32.0;
        Styles.Add(St(x => x.OfType<Button>(), (Button.MinHeightProperty, H), (Button.PaddingProperty, new Thickness(12, 4)),
            (Button.VerticalAlignmentProperty, VerticalAlignment.Center), (Button.VerticalContentAlignmentProperty, VerticalAlignment.Center)));
        Styles.Add(St(x => x.OfType<ComboBox>(), (ComboBox.MinHeightProperty, H), (ComboBox.VerticalAlignmentProperty, VerticalAlignment.Center)));
        Styles.Add(St(x => x.OfType<AutoCompleteBox>(), (AutoCompleteBox.MinHeightProperty, H), (AutoCompleteBox.VerticalAlignmentProperty, VerticalAlignment.Center)));
        Styles.Add(St(x => x.OfType<NumericUpDown>(), (NumericUpDown.MinHeightProperty, H), (NumericUpDown.VerticalAlignmentProperty, VerticalAlignment.Center)));
        Styles.Add(St(x => x.OfType<TextBox>(), (TextBox.MinHeightProperty, H)));
        Styles.Add(St(x => x.OfType<TextBox>().Class("multiline"), (TextBox.MinHeightProperty, 80.0)));
        // 탭 스트립(영역/학급): 아이템을 탭처럼 여백
        Styles.Add(St(x => x.OfType<ListBox>().Class("tabs").Descendant().OfType<ListBoxItem>(),
            (ListBoxItem.PaddingProperty, new Thickness(12, 6)), (ListBoxItem.MarginProperty, new Thickness(0, 0, 3, 3))));
        // 엑셀식 그리드 머리글(열·행) 회색 강조
        Styles.Add(St(x => x.OfType<DataGridColumnHeader>(),
            (DataGridColumnHeader.BackgroundProperty, Brush.Parse("#eef0f3")),
            (DataGridColumnHeader.FontWeightProperty, FontWeight.SemiBold),
            (DataGridColumnHeader.HorizontalContentAlignmentProperty, HorizontalAlignment.Center),
            (DataGridColumnHeader.VerticalContentAlignmentProperty, VerticalAlignment.Center),
            (DataGridColumnHeader.PaddingProperty, new Thickness(3, 1)),
            (DataGridColumnHeader.MinHeightProperty, 24.0),
            (DataGridColumnHeader.ClipToBoundsProperty, false),
            (DataGridColumnHeader.SeparatorBrushProperty, Brush.Parse("#c8ccd2"))));
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<DataGridColumnHeader>((h, _) => TrimHeaderChrome(h));
        // 헤더 안 TextBlock: 잘림 방지 + 세로 중앙(테마 기본 clip으로 글자 하단이 잘리던 문제)
        Styles.Add(St(x => x.OfType<DataGridColumnHeader>().Descendant().OfType<TextBlock>(),
            (TextBlock.TextTrimmingProperty, TextTrimming.None), (TextBlock.MarginProperty, new Thickness(0)),
            (TextBlock.TextWrappingProperty, TextWrapping.NoWrap),                       // 줄바꿈 끔(불러오기 auto-fit이 폭 보장) — 어색한 중간 줄바꿈 방지
            (TextBlock.TextAlignmentProperty, TextAlignment.Center),                     // 전부 가운데 정렬
            (TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center),
            (TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center)));
        Styles.Add(St(x => x.OfType<DataGridCell>(), (DataGridCell.PaddingProperty, new Thickness(4, 0)),
            (DataGridCell.MinHeightProperty, 0.0),
            (DataGridCell.VerticalContentAlignmentProperty, VerticalAlignment.Stretch)));   // 래퍼 Border가 셀 높이 채움(마커 실선)
        Styles.Add(St(x => x.OfType<DataGridRow>(), (DataGridRow.MinHeightProperty, 0.0)));
        // 셀 안 TextBlock 자체 여백 제거(엑셀식 밀착) — DataGridTextColumn 기본 좌측 여백 상쇄
        Styles.Add(St(x => x.OfType<DataGridCell>().Descendant().OfType<TextBlock>(),
            (TextBlock.MarginProperty, new Thickness(0)), (TextBlock.PaddingProperty, new Thickness(0)),
            (TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center)));
        // 숨김 열 경계 강조 세로선(래퍼 Border 테두리) — 테마색 실선, 셀 세로 구분선 덮음
        Styles.Add(St(x => x.OfType<DataGridCell>().Class("hidemarkR"), (DataGridCell.PaddingProperty, new Thickness(4, 0, 0, 0))));   // 오른쪽 패딩 0 → 경계에 밀착
        Styles.Add(St(x => x.OfType<DataGridCell>().Class("hidemarkL"), (DataGridCell.PaddingProperty, new Thickness(0, 0, 4, 0))));
        Styles.Add(St(x => x.OfType<DataGridCell>().Class("hidemarkR").Descendant().OfType<Border>().Class("cellwrap"),
            (Border.BorderBrushProperty, Brush.Parse(SgbIcon.Accent)), (Border.BorderThicknessProperty, new Thickness(0, 0, 2, 0))));
        Styles.Add(St(x => x.OfType<DataGridCell>().Class("hidemarkL").Descendant().OfType<Border>().Class("cellwrap"),
            (Border.BorderBrushProperty, Brush.Parse(SgbIcon.Accent)), (Border.BorderThicknessProperty, new Thickness(2, 0, 0, 0))));
    }

    // ── 생성 모드 = 영역 탭 + 입력/옵션/형태소/규정 + 체크박스 시트(파이썬 동일) ──
    private Control BuildGenerate()
    {
        var areaStrip = new ListBox { SelectionMode = SelectionMode.Single, Background = Brushes.Transparent };
        areaStrip.Classes.Add("tabs");
        areaStrip.ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel { Orientation = Orientation.Horizontal });
        foreach (var a in Prompts.Areas) areaStrip.Items.Add(a.Title);
        areaStrip.SelectedIndex = 0;
        AreaSpec Area() => Prompts.Areas[Math.Max(0, areaStrip.SelectedIndex)];

        var subject = new AutoCompleteBox { Width = 220, Watermark = "예) 수학, 통합과학 (선택 필수)", FilterMode = AutoCompleteFilterMode.Contains };
        void ReloadSubjects() { subject.ItemsSource = (_settings.Get<string[]>("subjects") ?? Array.Empty<string>()).ToList(); }
        ReloadSubjects();
        var tone = new ComboBox { Width = 150 }; foreach (var t in TonePresets) tone.Items.Add(t); tone.SelectedIndex = 0;
        var length = new ComboBox { Width = 160 }; foreach (var l in LengthPresets) length.Items.Add(l); length.SelectedIndex = 0;
        var genOpts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = {
            new TextBlock { Text = "톤", VerticalAlignment = VerticalAlignment.Center }, tone,
            new TextBlock { Text = "분량", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,0,0) }, length } };
        var learnLabel = new TextBlock { Foreground = Brush.Parse("#2e7d32") };
        void RefreshLearn() => learnLabel.Text = _store.CountLearned(Area().Key) > 0 ? $"이 영역 학습 예시 {_store.CountLearned(Area().Key)}건 반영" : "";

        var input = new TextBox { Watermark = Area().InputHint, AcceptsReturn = true, Height = 80, TextWrapping = TextWrapping.Wrap };
        EnableAltEnterNewline(input);   // 엑셀처럼 Alt+Enter 로도 줄바꿈
        var morph = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var morphBox = new Border { Background = Brush.Parse("#fafafa"), BorderBrush = Brush.Parse("#e0e0e0"), BorderThickness = new Thickness(1), Height = 46, Padding = new Thickness(6, 4), Child = new ScrollViewer { Content = morph } };
        var compliance = new TextBlock { Foreground = Brush.Parse("#c62828"), FontSize = 11, TextWrapping = TextWrapping.Wrap };
        var complianceRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5, IsVisible = false,
            Children = { SgbIcon.Make("alert", 13, "#c62828"), compliance },
        };
        var legend = new TextBlock { FontSize = 11, Foreground = Brush.Parse("#666"), Inlines = {
            new Run { Text = "형태소 점검: " }, new Run { Text = "■ 사전에 없는 말", Foreground = Brush.Parse("#e65100"), FontWeight = FontWeight.Bold },
            new Run { Text = "  " }, new Run { Text = "■ 영문/한자", Foreground = Brush.Parse("#1565c0"), FontWeight = FontWeight.Bold },
            new Run { Text = "  ■ 정상·조사", Foreground = Brush.Parse("#999") } } };
        var termBtn = new Button { Content = IconText("tag", "선택 단어 용어 등록", 15) };
        termBtn.Click += (_, _) => { var sel = (input.SelectedText ?? "").Trim(); if (sel.Length >= 2 && _glossary.Add(sel)) { UpdateMorph(input.Text ?? "", morph); RefreshLearn(); } };

        // 형태소 실시간 점검(디바운스) — kiwi 지연 로드
        DispatcherTimer? morphTimer = null;
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            complianceRow.IsVisible = false;
            var v = Compliance.Summary(input.Text ?? "");
            if (v.Length > 0) { compliance.Text = v; complianceRow.IsVisible = true; }
            morphTimer?.Stop();
            morphTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            morphTimer.Tick += (_, _) => { morphTimer!.Stop(); _ = UpdateMorphAsync(input.Text ?? "", morph); };
            morphTimer.Start();
        };

        var mode = new ComboBox { Width = 200 };
        mode.Items.Add("내 문장 변형(같은 의미)"); mode.Items.Add("키워드로 새로 생성"); mode.SelectedIndex = 0;
        void SyncMode() { genOpts.IsVisible = mode.SelectedIndex == 1; }
        mode.SelectionChanged += (_, _) => SyncMode(); SyncMode();
        var genBtn = new Button { Content = "선택한 행 채우기", FontWeight = FontWeight.Bold, Padding = new Thickness(16, 6), Background = Brush.Parse("#4f46e5"), Foreground = Brushes.White };
        var status = new TextBlock { Foreground = Brush.Parse("#666"), Text = "행 번호(라벨)를 클릭해 선택하고 '선택한 행 채우기'를 누르세요.", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

        // 시트(학급 서브탭 + 체크박스 + 학번/이름/내용)
        var classStrip = new ListBox { SelectionMode = SelectionMode.Single, Background = Brushes.Transparent, MinWidth = 100 };
        classStrip.Classes.Add("tabs");
        classStrip.ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel { Orientation = Orientation.Horizontal });
        string CurClass() => classStrip.SelectedItem as string ?? "";
        bool suppress = false;
        string loadedClass = "";   // 지금 표에 떠 있는 학급 — ＋ 탭을 누른 뒤 강조를 이 탭으로 되돌림
        Action? refreshSheetEnabled = null;   // 시트 유무에 따라 표·버튼 켜기/끄기(아래에서 레이아웃을 만든 뒤 연결)
        bool generating = false;              // 생성 중에만 '선택한 행 채우기'를 잠근다(버튼 상태를 따로 두지 않으면 한 번 꺼진 뒤 다시 안 켜짐)
        var rows = new ObservableCollection<RowVm>();
        // 저장 전 바뀐 행 — 빨간 글씨로 표시하고, 원하면 그 행만 모아 본다. 저장하면 둘 다 해제.
        var dirtyRows = new HashSet<RowVm>();                       // '수정한 행만 보기'용
        var dirtyCells = new HashSet<(RowVm row, string path)>();      // 빨간 글씨로 표시할 칸
        var baseText = new Dictionary<(RowVm row, string path), string>();   // 그 칸의 저장 당시 내용(여기서 달라진 뒷부분만 빨강)
        static string ValueOf(RowVm r, string path) => path == "Num" ? r.Num : path == "Name" ? r.Name : path == "Content" ? r.Content
            : (path.StartsWith('[') && path.EndsWith(']') ? r[path[1..^1]] : "");
        bool onlyDirty = false;
        Action? syncDirtyView = null;   // '수정한 행만' 버튼 상태 갱신(툴바를 만든 뒤 연결)
        var grid = new DataGrid
        {
            ItemsSource = rows, AutoGenerateColumns = false, IsReadOnly = false,
            GridLinesVisibility = DataGridGridLinesVisibility.All,
            HeadersVisibility = DataGridHeadersVisibility.All,   // 열 + 행 머리글(엑셀식)
            RowHeaderWidth = 34, ColumnHeaderHeight = 30,   // 헤더 NoWrap 단일 줄 → 고정 높이(코너 체크박스와 정렬)
            CanUserResizeColumns = true, CanUserSortColumns = false,
            ClipboardCopyMode = DataGridClipboardCopyMode.None,   // Ctrl+C 는 아래에서 직접 처리(템플릿 열은 기본 복사가 빈 값)
            SelectionMode = DataGridSelectionMode.Extended,
            BorderThickness = new Thickness(1), BorderBrush = Brush.Parse("#b5b5b5"),
            HorizontalGridLinesBrush = Brush.Parse("#d9d9d9"), VerticalGridLinesBrush = Brush.Parse("#d9d9d9"),
        };
        var rowHeights = new Dictionary<RowVm, double>();   // 행별 사용자 지정 높이(엑셀식 개별 조절)
        double zoom = 1.0;   // Ctrl+휠 시트 배율 — 열 너비는 배율 1 기준으로 저장·복원
        // 내용 열(2) = 남는 폭 채우기. star 폭을 쓰면 DataGrid가 '가로로 넘칠 때·마지막 열'엔 모든 열의 너비 조절을 막아
        // (CanResizeColumn) 조절 화살표가 들쭉날쭉했음 → 전 열 픽셀 폭 + 내용 열만 여기서 계산. 사용자가 내용 열을 직접 조절하면 채우기 해제(시트별 저장).
        bool contentFill = true; double lastFit = -1;
        void FitContent()
        {
            if (!contentFill || grid.Columns.Count < 3 || !grid.Columns[2].IsVisible) return;
            double avail = grid.GetVisualDescendants().OfType<DataGridColumnHeadersPresenter>().FirstOrDefault()?.Bounds.Width ?? 0;   // 셀 영역 폭(행 머리글·세로 스크롤바 제외)
            if (avail <= 0) avail = grid.Bounds.Width - grid.RowHeaderWidth - 20;   // 머리글 영역을 못 찾으면 표 폭 - 행 머리글 - 스크롤바 여유
            if (avail <= 0) return;
            double others = grid.Columns.Where((c, i) => i != 2 && c.IsVisible).Sum(c => c.Width.IsAbsolute ? c.Width.Value : c.ActualWidth);
            lastFit = Math.Round(Math.Max(Math.Max(grid.Columns[2].MinWidth, 200 * zoom), avail - others - 2));   // 너무 좁으면 최소 폭 + 가로 스크롤
            grid.Columns[2].Width = new DataGridLength(lastFit);
        }
        grid.PropertyChanged += (_, e) => { if (e.Property == Visual.BoundsProperty) Dispatcher.UIThread.Post(FitContent); };   // 창 크기 변경
        grid.LoadingRow += (_, e) =>
        {
            e.Row.Header = (e.Row.GetIndex() + 1).ToString();   // 행 번호(라벨)
            e.Row.Height = e.Row.DataContext is RowVm vm && rowHeights.TryGetValue(vm, out var h) ? h : double.NaN;  // 지정 없으면 내용 맞춤 자동
        };
        // TemplateColumn: DataGridTextColumn이 셀 TextBlock에 넣는 로컬 여백을 우회 → 엑셀식 밀착 여백 완전 통제
        DataGridColumn Col(string header, string bindPath, DataGridLength w, bool wrap = false) => new DataGridTemplateColumn
        {
            Header = header, Width = w, CanUserResize = true, MinWidth = HdrMin(header),
            CellTemplate = new FuncDataTemplate<RowVm>((vm, _) =>
            {
                var tb = new TextBlock
                {
                    Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                };
                // 저장 전 바뀐 칸은 '새로 붙은 부분'만 빨간 글씨 — 원래 있던 문장은 검은색 그대로라 읽기 쉽다.
                // (바뀐 칸만 이렇게 직접 그리고, 나머지는 평소대로 바인딩)
                if (vm != null && baseText.TryGetValue((vm, bindPath), out var was))
                {
                    string cur = ValueOf(vm, bindPath);
                    int keep = 0;
                    while (keep < was.Length && keep < cur.Length && was[keep] == cur[keep]) keep++;
                    if (keep > 0) tb.Inlines!.Add(new Run(cur[..keep]));
                    if (keep < cur.Length) tb.Inlines!.Add(new Run(cur[keep..]) { Foreground = Brush.Parse("#c62828") });
                }
                else tb[!TextBlock.TextProperty] = new Binding(bindPath);
                var b = new Border { Child = tb, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };   // 숨김 경계 강조선용 래퍼
                b.Classes.Add("cellwrap");
                return b;
            }),
            CellEditingTemplate = new FuncDataTemplate<RowVm>((_, _) =>
            {
                var editor = new TextBox
                {
                    [!TextBox.TextProperty] = new Binding(bindPath) { Mode = BindingMode.TwoWay },
                    Margin = new Thickness(0), Padding = new Thickness(3, 0), MinHeight = 0,
                    BorderThickness = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Center,
                    TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                };
                EnableAltEnterNewline(editor);   // 엑셀처럼 Alt+Enter = 칸 안에서 줄바꿈
                return editor;
            }),
        };
        // 파이썬 class_tab.py 구조: 학번·이름 = 고정(FIXED=2), 그 뒤 '내용' 열들(첫 내용 열 = Content)
        const int Fixed = 2;        // 학번·이름 (삭제 불가)
        const int CoreCols = 3;     // 학번·이름·내용(첫 content 열) — 그리드 인덱스 0,1,2
        string numLabel = "학번", nameLabel = "이름", contentLabel = "내용";
        grid.Columns.Add(Col(numLabel, "Num", new DataGridLength(68)));
        grid.Columns.Add(Col(nameLabel, "Name", new DataGridLength(90)));
        grid.Columns.Add(Col(contentLabel, "Content", new DataGridLength(300), wrap: true));   // 내용 열 = 픽셀 폭, 남는 공간은 FitContent가 채움(star 미사용)
        var extraCols = new List<(string id, string label)>();
        int extraSeq = 0;
        var sheetMsg = new TextBlock { Foreground = Brush.Parse("#666") };
        // 시트 아래 메시지는 학급 탭(영역별)마다 따로 — 탭을 옮기면 그 탭의 마지막 메시지(없으면 빈칸)를 보여줌
        var sheetMsgs = new Dictionary<string, string>();
        bool msgSwitching = false;
        string MsgKey() => $"{Area().Key}/{CurClass()}";
        sheetMsg.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty && !msgSwitching) sheetMsgs[MsgKey()] = sheetMsg.Text ?? ""; };
        void ShowTabMsg() { msgSwitching = true; sheetMsg.Text = sheetMsgs.TryGetValue(MsgKey(), out var m) ? m : ""; msgSwitching = false; }
        void SetMsgFor(string key, string text) { if (key == MsgKey()) sheetMsg.Text = text; else sheetMsgs[key] = text; }   // 비동기 작업이 끝났을 때 탭이 바뀌었으면 원래 탭에 보관
        // 1회 학습 데이터 정리 — 예전 시트 저장 버그로 쌓인 숫자·학기 값·중복 예시 삭제, 학생 이름이던 키워드 비움(백업 후)
        // (특정 학급 탭 일이 아니므로 위쪽 상태 줄에 표시)
        try
        {
            int cleaned = _store.CleanupLearnedV1(Path.Combine(_dataDir, "memory.before-cleanup.sqlite3"));
            if (cleaned > 0) status.Text = $"학습 데이터 정리: 문장이 아니거나 중복된 예시 {cleaned}건 삭제 (백업: memory.before-cleanup.sqlite3)";
        }
        catch (Exception cex) { status.Text = "학습 데이터 정리 실패: " + cex.Message; }
        // 키워드 빈 학습 예시 → 문장 속 명사로 채움(형태소 모델이 이미 있을 때만 · 분석은 백그라운드, DB 기록은 UI 스레드)
        var needKw = _store.ExamplesMissingKeywords();
        if (needKw.Count > 0 && KiwiModelReady(KiwiModelPath()))
            _ = Task.Run(() =>
            {
                var filled = needKw.Select(e => (e.id, kw: LearnKeywords(e.text))).Where(x => x.kw.Length > 0).ToList();
                Dispatcher.UIThread.Post(() => { foreach (var (id, kw) in filled) _store.SetKeywords(id, kw); });
            });
        // 생성 대상 열 콤보(RefreshColCombo) — 되돌리기 복원(RebuildExtraColumns)이 참조하므로 먼저 선언
        // 모든 열 표시, 기본은 영역 탭 이름에 가까운 열 → 빈 열 순 자동 선택, 최종 선택은 사용자(1·2학기 분리 대비)
        var colCombo = new ComboBox { MinWidth = 120 };
        // ── 되돌리기(Ctrl+Z)·다시 실행(Ctrl+Y/Ctrl+Shift+Z): 시트 편집 직전마다 스냅샷 ──
        var undo = new List<SheetSnap>(); var redo = new List<SheetSnap>();
        SheetSnap Snap() => new(rows.Select(r => (r, r.Num, r.Name, r.Content, new Dictionary<string, string>(r.Extra))).ToList(),
            extraCols.ToList(), numLabel, nameLabel, contentLabel);
        void Push(List<SheetSnap> stack, SheetSnap s) { stack.Add(s); if (stack.Count > 100) stack.RemoveAt(0); }
        void PushUndo() { Push(undo, Snap()); redo.Clear(); }
        void RestoreSnap(SheetSnap s)
        {
            rows.Clear();
            foreach (var (vm, num, name, content, extra) in s.Rows) { vm.Num = num; vm.Name = name; vm.Content = content; vm.Extra = new(extra); rows.Add(vm); }
            numLabel = s.NumLabel; nameLabel = s.NameLabel; contentLabel = s.ContentLabel;
            grid.Columns[0].Header = numLabel; grid.Columns[1].Header = nameLabel; grid.Columns[2].Header = contentLabel;
            grid.Columns[0].MinWidth = HdrMin(numLabel); grid.Columns[1].MinWidth = HdrMin(nameLabel); grid.Columns[2].MinWidth = HdrMin(contentLabel);
            if (!s.Ext.SequenceEqual(extraCols)) { extraCols.Clear(); extraCols.AddRange(s.Ext); RebuildExtraColumns(); }
            RefreshKeep();
        }
        void Step(List<SheetSnap> from, List<SheetSnap> to, string emptyMsg, string doneMsg)
        {
            if (from.Count == 0) { sheetMsg.Text = emptyMsg; return; }
            Push(to, Snap()); var s = from[^1]; from.RemoveAt(from.Count - 1);
            RestoreSnap(s); sheetMsg.Text = doneMsg;
        }
        // 셀 직접 편집: 편집 시작 시 스냅샷, 값이 실제로 바뀐 경우에만 되돌리기 목록에 등록
        SheetSnap? editSnap = null; RowVm? editRow = null; int editCol = -1; string editOld = "";
        grid.BeginningEdit += (_, e) =>
        {
            if (e.Row.DataContext is not RowVm r) return;
            editSnap = Snap(); editRow = r; editCol = grid.Columns.IndexOf(e.Column); editOld = GetCell(r, editCol);
        };
        grid.CellEditEnded += (_, e) =>
        {
            if (editSnap != null && editRow != null && GetCell(editRow, editCol) != editOld)
            {
                Push(undo, editSnap); redo.Clear();
                MarkDirty(editRow, editCol, editOld); Dispatcher.UIThread.Post(Bind);   // 바뀐 부분 빨간 표시
            }
            editSnap = null; editRow = null;
        };
        // 창 전체(버블) — 셀 편집 중·입력칸의 TextBox는 자체 되돌리기로 Handled 처리하므로 여기로 안 옴
        KeyDown += (_, e) =>
        {
            if (!grid.IsEffectivelyVisible || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (e.Key == Key.Z && !shift) { Step(undo, redo, "되돌릴 작업이 없습니다.", "되돌림 (다시 실행: Ctrl+Y)"); e.Handled = true; }
            else if (e.Key == Key.Y || (e.Key == Key.Z && shift)) { Step(redo, undo, "다시 실행할 작업이 없습니다.", "다시 실행함"); e.Handled = true; }
        };
        // 마지막 선택이 행 머리글 클릭(행 전체)인지 셀 클릭인지 — Delete 범위 결정
        bool selByRowHeader = false;
        grid.AddHandler(InputElement.PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed) return;
            var src = e.Source as Visual;
            if (src?.FindAncestorOfType<DataGridRowHeader>(includeSelf: true) != null) selByRowHeader = true;
            else if (src?.FindAncestorOfType<DataGridCell>(includeSelf: true) != null) selByRowHeader = false;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        void RefreshColCombo(bool resetDefault)
        {
            var headers = grid.Columns.Select(c => c.Header as string ?? "").ToList();
            string? prev = colCombo.SelectedItem as string;
            colCombo.ItemsSource = headers;
            int target;
            if (!resetDefault && prev != null && headers.IndexOf(prev) >= 0)
                target = headers.IndexOf(prev);                      // 사용자 선택 유지
            else
            {
                // 자동 선택: ① 영역 탭 이름과 가장 가까운 라벨의 열(동점이면 빈 열 우선) ② 라벨은 있는데 비어 있는 열 ③ 첫 내용 열
                target = Math.Min(2, headers.Count - 1);
                var area = Area();
                double best = 0; bool bestEmpty = false; int byName = -1, emptyCol = -1;
                for (int di = 2; di < grid.Columns.Count && di < headers.Count; di++)
                {
                    bool empty = rows.All(r => GetCell(r, di).Trim().Length == 0);
                    double s = AreaNameScore(area, headers[di]);
                    if (s > best || (s > 0 && s == best && empty && !bestEmpty)) { best = s; bestEmpty = empty; byName = di; }
                    if (emptyCol < 0 && empty && headers[di].Trim().Length > 0) emptyCol = di;
                }
                if (byName >= 0) target = byName; else if (emptyCol >= 0) target = emptyCol;
            }
            colCombo.SelectedIndex = Math.Max(0, target);
        }
        // 숨김 열 경계에 강조 세로선(왼쪽 보이는 이웃 열의 오른쪽 테두리 = hidemarkR)
        // 머리글 구분선까지 강조색 연결 — HeaderCell이 internal이라 비주얼 트리에서 헤더를 찾아 보이는 열 순서로 매핑
        void ApplyHeaderMarkers()
        {
            // filler 헤더(Content null) 제외 + 실제 X좌표로 좌→우 정렬 → 보이는 열 순서와 정확히 매핑
            var headers = grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
                .Where(h => h.Content != null)
                .Select(h => (h, x: h.TranslatePoint(new Point(0, 0), grid)?.X ?? double.MaxValue))
                .OrderBy(t => t.x).Select(t => t.h).ToList();
            var vis = grid.Columns.Where(c => c.IsVisible).ToList();
            foreach (var h in headers) { h.SeparatorBrush = Brush.Parse("#c8ccd2"); TrimHeaderChrome(h); }
            for (int k = 0; k < headers.Count && k < vis.Count; k++)
                if (vis[k].CellStyleClasses.Contains("hidemarkR")) headers[k].SeparatorBrush = Brush.Parse(SgbIcon.Accent);
        }
        void UpdateHideMarkers()
        {
            foreach (var c in grid.Columns) { c.CellStyleClasses.Remove("hidemarkR"); c.CellStyleClasses.Remove("hidemarkL"); }
            for (int i = 0; i < grid.Columns.Count; i++)
            {
                if (grid.Columns[i].IsVisible) continue;
                int L = -1; for (int j = i - 1; j >= 0; j--) if (grid.Columns[j].IsVisible) { L = j; break; }
                if (L >= 0) { if (!grid.Columns[L].CellStyleClasses.Contains("hidemarkR")) grid.Columns[L].CellStyleClasses.Add("hidemarkR"); }
                else { int R = -1; for (int j = i + 1; j < grid.Columns.Count; j++) if (grid.Columns[j].IsVisible) { R = j; break; } if (R >= 0 && !grid.Columns[R].CellStyleClasses.Contains("hidemarkL")) grid.Columns[R].CellStyleClasses.Add("hidemarkL"); }
            }
            Dispatcher.UIThread.Post(ApplyHeaderMarkers);   // 레이아웃 후 헤더 구분선 반영
            Dispatcher.UIThread.Post(FitContent);           // 열 추가·삭제·숨김·불러오기 후 내용 열 폭 재계산
        }
        void RebuildExtraColumns()   // 첫 content 열(내용) 뒤 추가 content 열 재구성
        {
            while (grid.Columns.Count > CoreCols) grid.Columns.RemoveAt(grid.Columns.Count - 1);
            foreach (var (id, label) in extraCols) grid.Columns.Add(Col(label, $"[{id}]", new DataGridLength(180), wrap: true));   // 추가 내용 열 고정 자연너비
            RefreshColCombo(false); UpdateHideMarkers();
        }
        void LoadRows()
        {
            rows.Clear(); extraCols.Clear(); numLabel = "학번"; nameLabel = "이름"; contentLabel = "내용";
            dirtyRows.Clear(); dirtyCells.Clear(); baseText.Clear(); onlyDirty = false;   // 다른 시트 → 빨간 표시·'수정한 행만' 해제
            undo.Clear(); redo.Clear();   // 다른 시트로 전환 → 되돌리기 기록 초기화
            ShowTabMsg();                 // 메시지도 이 탭 것으로
            contentFill = true;           // 기본 = 내용 열 채우기(저장된 보기가 있으면 아래에서 덮어씀) — 이전 시트 설정이 남지 않게
            loadedClass = CurClass() is { Length: > 0 } lc && lc != "＋" ? lc : "";
            if (CurClass() is { Length: > 0 } cc && cc != "＋")
            {
                var (nlbl, mlbl, clbl, ext, rr) = RosterData.ReadRowsExtended(_dataDir, Area().Key, cc);
                numLabel = nlbl; nameLabel = mlbl; contentLabel = clbl; extraCols.AddRange(ext);
                foreach (var (nu, na, co, ev) in rr)
                {
                    var vm = new RowVm { Num = nu, Name = na, Content = co };
                    for (int i = 0; i < ext.Count && i < ev.Count; i++) vm.Extra[ext[i].id] = ev[i];
                    rows.Add(vm);
                }
            }
            if (loadedClass.Length > 0)
                for (int i = rows.Count; i < 50; i++) rows.Add(new RowVm());   // 기본 50행(학급 25명+ 여유). 시트가 없으면 빈 표도 만들지 않음
            grid.Columns[0].Header = numLabel; grid.Columns[1].Header = nameLabel; grid.Columns[2].Header = contentLabel;
            grid.Columns[0].MinWidth = HdrMin(numLabel); grid.Columns[1].MinWidth = HdrMin(nameLabel); grid.Columns[2].MinWidth = HdrMin(contentLabel);
            RebuildExtraColumns();
            RefreshColCombo(true);   // 로드 시 생성 대상 열 자동 선택(영역 탭 이름 → 빈 열 순)
            // 저장된 보기 상태(열 고정·숨김·너비·행높이) 복원
            rowHeights.Clear(); grid.FrozenColumnCount = 0;
            foreach (var c in grid.Columns) c.IsVisible = true;
            if (CurClass() is { Length: > 0 } vc && vc != "＋")
            {
                var view = RosterData.ReadSheetView(_dataDir, Area().Key, vc);
                contentFill = view.contentFill;
                for (int i = 0; i < grid.Columns.Count; i++)
                {
                    if (view.hidden.Contains(i)) grid.Columns[i].IsVisible = false;
                    // 내용 열(2)은 채우기 모드면 FitContent가 계산, 직접 조절했던 시트면 저장 폭. 나머지는 저장 폭(헤더 잘림 방지 위해 MinWidth 이상).
                    if ((i != 2 || !contentFill) && i < view.colWidths.Count && view.colWidths[i] > 0) grid.Columns[i].Width = new DataGridLength(Math.Max(view.colWidths[i] * zoom, grid.Columns[i].MinWidth));
                }
                grid.FrozenColumnCount = Math.Clamp(view.frozen, 0, Math.Max(0, grid.Columns.Count - 1));
                foreach (var kv in view.rowHeights) if (kv.Key < rows.Count) rowHeights[rows[kv.Key]] = kv.Value;
            }
            UpdateHideMarkers();
            Bind();   // 행이 복원 전에 먼저 생성됨 → LoadingRow 재실행으로 저장된 행 높이 적용
            refreshSheetEnabled?.Invoke();
        }
        void SaveView()   // 보기 상태를 roster JSON에 저장(세션 넘어 유지)
        {
            string k = CurClass(); if (k.Length == 0 || k == "＋") return;
            var hidden = Enumerable.Range(0, grid.Columns.Count).Where(i => !grid.Columns[i].IsVisible).ToList();
            var widths = grid.Columns.Select(c => (c.Width.IsAbsolute ? c.Width.Value : c.ActualWidth) / zoom).ToList();   // 확대 상태여도 배율 1 기준 폭 저장
            // 행 높이 키 = 저장 후 다시 불러왔을 때의 행 위치. 저장은 빈 행을 빼고 당겨 쓰므로(WriteRowsExtended) 같은 규칙으로 인덱스 변환.
            bool Empty(RowVm r) => string.IsNullOrWhiteSpace(r.Num) && string.IsNullOrWhiteSpace(r.Name) && string.IsNullOrWhiteSpace(r.Content)
                                   && extraCols.All(c => string.IsNullOrWhiteSpace(r[c.id]));
            var savedIdx = new Dictionary<RowVm, int>();
            int filled = 0, lastFilled = -1;
            for (int i = 0; i < rows.Count; i++) if (!Empty(rows[i])) { savedIdx[rows[i]] = filled++; lastFilled = i; }
            for (int i = lastFilled + 1; i < rows.Count; i++) savedIdx[rows[i]] = filled + (i - lastFilled - 1);   // 끝쪽 빈 행(불러올 때 50행까지 채움)
            var rh = new Dictionary<int, double>();
            foreach (var kv in rowHeights) if (savedIdx.TryGetValue(kv.Key, out var idx)) rh[idx] = kv.Value;   // 중간 빈 행은 저장 시 사라지므로 제외
            RosterData.WriteSheetView(_dataDir, Area().Key, k, grid.FrozenColumnCount, hidden, widths, rh, contentFill);
        }
        void ReloadSheet()
        {
            var names = RosterData.ClassNames(_dataDir, Area().Key).ToList(); names.Add("＋");   // 엑셀식 ＋ 탭
            suppress = true; classStrip.ItemsSource = names; if (classStrip.SelectedIndex < 0 && names.Count > 1) classStrip.SelectedIndex = 0; suppress = false;
            LoadRows();
        }
        classStrip.SelectionChanged += (_, _) =>
        {
            if (suppress) return;
            if (CurClass() == "＋")   // ＋ 탭 = 새 학급 추가(엑셀식)
            {
                ShowPrompt(classStrip, "", "새 학급 이름", name => { RosterData.WriteRows(_dataDir, Area().Key, name, Array.Empty<(string, string, string)>()); ReloadSheet(); classStrip.SelectedItem = name; });
                // 이름 입력 중·취소 시 강조는 지금 보고 있는 학급 탭으로(예전: 무조건 첫 탭으로 옮겨져 보이는 표와 강조가 어긋났음)
                suppress = true;
                if (loadedClass.Length > 0 && classStrip.Items.Cast<object>().Contains(loadedClass)) classStrip.SelectedItem = loadedClass;
                else classStrip.SelectedIndex = -1;
                suppress = false;
            }
            else LoadRows();
        };
        classStrip.DoubleTapped += (_, _) => { var cur = CurClass(); if (cur.Length > 0 && cur != "＋") ShowPrompt(classStrip, cur, "학급 이름 변경", nn => { if (RosterData.RenameClass(_dataDir, Area().Key, cur, nn)) { ReloadSheet(); classStrip.SelectedItem = nn; } }); };

        // 입력칸·과목은 영역 탭마다 따로 보관(예전: 모든 영역이 한 칸을 공유해 탭을 옮기면 남의 글이 보였음)
        var areaInputs = new Dictionary<string, (string input, string subject)>();
        string prevAreaKey = Area().Key;
        areaStrip.SelectionChanged += (_, _) =>
        {
            areaInputs[prevAreaKey] = (input.Text ?? "", subject.Text ?? "");
            prevAreaKey = Area().Key;
            var keep = areaInputs.TryGetValue(prevAreaKey, out var v) ? v : (input: "", subject: "");
            input.Text = keep.input; subject.Text = keep.subject;
            subject.IsVisible = Area().SubjectField; input.Watermark = Area().InputHint; RefreshLearn(); classStrip.SelectedIndex = -1; ReloadSheet();
        };
        subject.IsVisible = Area().SubjectField;
        RefreshLearn(); ReloadSheet();

        genBtn.Click += async (_, _) =>
        {
            var selRows = grid.SelectedItems.Cast<RowVm>().OrderBy(r => rows.IndexOf(r)).ToList();
            if (selRows.Count == 0) { status.Text = "채울 행을 먼저 선택하세요(왼쪽 행 번호 클릭 · Ctrl/Shift로 여러 개)."; return; }
            string text = (input.Text ?? "").Trim();
            if (text.Length == 0) { status.Text = "입력하세요."; return; }
            int n = selRows.Count;
            var areaSpec = Area(); bool gen = mode.SelectedIndex == 1;
            string subj = subject.IsVisible ? (subject.Text ?? "").Trim() : "";
            // 세특은 과목 필수(변형·생성 모두) — 과목 없이 만들면 엉뚱한 문장이 나옴. 파이썬 area_tab._on_generate와 동일.
            if (areaSpec.SubjectField && subj.Length == 0)
            {
                status.Text = "세부능력 및 특기사항은 '과목'을 먼저 선택(또는 입력)하세요. 과목에 맞는 서술어·표현으로 생성됩니다.";
                subject.Focus(); return;
            }
            // 안전장치: '내 문장 변형' 모드에 키워드성 입력이 오면 차단(실수 방지)
            if (!gen)
            {
                try { EnsureKiwi(); } catch { }
                if (Paraphrase.LooksLikeKeywords(text, _kiwi))
                {
                    status.Text = "'내 문장 변형(같은 의미)'은 완성된 문장을 넣어야 합니다. 키워드로 새 문장을 만들려면 '키워드로 새로 생성' 모드를 선택하세요.";
                    return;
                }
            }
            string toneT = tone.SelectedItem as string ?? ""; if (toneT == "기본") toneT = "";
            string lenT = length.SelectedIndex == 0 ? "" : (length.SelectedItem as string ?? "");
            var terms = _glossary.AllTerms();
            generating = true; refreshSheetEnabled?.Invoke(); status.Text = $"{selRows.Count}개 생성 중… (최초 로딩 수십 초)";
            try
            {
                var outv = await Task.Run(() =>
                {
                    EnsureEngines();
                    var rej = _store.RejectedTexts(areaSpec.Key);
                    return gen
                        ? Paraphrase.GenerateFromKeywords(areaSpec, _store, _engine!, _kiwi!, subj, text, toneT, lenT, n, terms)
                        : Paraphrase.LlmParaphrase(text, n, _engine!, _kiwi!, terms, rej, subj);
                });
                // 생성 대상 열(콤보 선택)에, 기존 내용 뒤로 이어붙임 — 생기부 개조식 연속 문단
                PushUndo();
                int tgt = colCombo.SelectedIndex; if (tgt < 0 || tgt >= grid.Columns.Count) tgt = 2;
                for (int i = 0; i < selRows.Count && i < outv.Count; i++)
                {
                    string prev = GetCell(selRows[i], tgt).Trim(), nw = outv[i].Trim();
                    SetCell(selRows[i], tgt, prev.Length > 0 ? $"{prev} {nw}" : nw);
                }
                onlyDirty = true;   // 채운 행만 모아 보기(저장하면 해제)
                Bind();
                RememberSubject(subj);
                status.Text = $"{Math.Min(outv.Count, selRows.Count)}개 채움. '저장'하면 학습에 반영됩니다.";
            }
            catch (Exception ex) { status.Text = "오류: " + ex.Message; }
            finally { generating = false; refreshSheetEnabled?.Invoke(); }
        };

        var addRow = new Button { Content = "행 추가" }; addRow.Click += (_, _) => rows.Add(new RowVm());
        var saveSheet = new Button { Content = IconText("save", "저장", 16, "#ffffff"), FontWeight = FontWeight.Bold, Background = Brush.Parse("#2e7d32"), Foreground = Brushes.White };
        // 저장은 순수하게 저장만 한다(학습은 학습 모드의 '입력 내용 스캔해 학습'에서 따로 실행)
        saveSheet.Click += (_, _) =>
        {
            string k = CurClass(); if (k.Length == 0 || k == "＋") { sheetMsg.Text = "저장할 학급 탭을 선택하세요(없으면 ＋ 로 추가)."; return; }
            RosterData.WriteRowsExtended(_dataDir, Area().Key, k, numLabel, nameLabel, contentLabel, extraCols,
                rows.Select(r => (r.Num, r.Name, r.Content, (IReadOnlyList<string>)extraCols.Select(c => r[c.id]).ToList())));
            SaveView();   // 열 고정·숨김·너비·행높이도 함께 저장
            dirtyRows.Clear(); dirtyCells.Clear(); baseText.Clear(); onlyDirty = false; Bind();   // 저장했으니 빨간 표시·'수정한 행만' 해제
            sheetMsg.Text = $"'{k}' 저장했습니다. 학습은 학습 모드에서 '입력 내용 스캔해 학습'을 누르세요.";
        };
        var importX = new Button { Content = IconText("import", "엑셀 불러오기") };
        importX.Click += async (_, _) =>
        {
            var f = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false }))?.FirstOrDefault();
            if (f == null) return;
            try
            {
                var (hdrs, xrows) = Importer.ParseXlsxFull(f.Path.LocalPath);   // 엑셀 = 새 시트로 통째 이식
                if (xrows.Count == 0) { sheetMsg.Text = "빈 엑셀입니다."; return; }
                // 시트에 내용이 있으면: 지우고 새로 만들지 / 취소
                bool hasData = rows.Any(r => r.Num.Length + r.Name.Length + r.Content.Length > 0 || extraCols.Any(c => r[c.id].Length > 0));
                if (hasData && !await ConfirmAsync("엑셀 불러오기", "현재 시트에 내용이 있습니다. 지우고 엑셀로 새 시트를 만들까요?", "지우고 새로 만들기", "취소"))
                { sheetMsg.Text = "취소됨."; return; }

                int ncol = Math.Max(hdrs.Count, xrows.Max(r => r.Count));
                while (hdrs.Count < ncol) hdrs.Add("");
                bool hasHeader = hdrs.Any(h => h.Trim().Length > 0);
                // 이름(헤더) 없는 열은 제외. 헤더 자체가 없으면 전체 유지(위치 기반).
                var keep = hasHeader ? Enumerable.Range(0, ncol).Where(c => hdrs[c].Trim().Length > 0).ToList()
                                     : Enumerable.Range(0, ncol).ToList();
                if (keep.Count == 0) keep.Add(0);
                int ecol = Math.Max(CoreCols, keep.Count);   // 모델상 코어 3열 유지
                int Kc(int i) => i < keep.Count ? keep[i] : -1;
                string ELbl(int i)
                {
                    int c = Kc(i);
                    if (c >= 0 && hasHeader && hdrs[c].Trim().Length > 0) return hdrs[c].Trim();
                    return i == 0 ? "학번" : i == 1 ? "이름" : i == 2 ? "내용" : $"내용{i - 1}";
                }
                PushUndo();
                rows.Clear(); extraCols.Clear();
                numLabel = ELbl(0); nameLabel = ELbl(1); contentLabel = ELbl(2);
                for (int i = 3; i < ecol; i++) { extraSeq++; extraCols.Add(("c" + extraSeq, ELbl(i))); }
                foreach (var xr in xrows)
                {
                    string Cell(int i) { int c = Kc(i); return c >= 0 && c < xr.Count ? xr[c] : ""; }
                    var vm = new RowVm { Num = Cell(0), Name = Cell(1), Content = Cell(2) };
                    for (int i = 3; i < ecol; i++) vm.Extra[extraCols[i - 3].id] = Cell(i);
                    rows.Add(vm);
                }
                for (int i = rows.Count; i < 50; i++) rows.Add(new RowVm());
                // 새 시트 → 보기 상태 초기화(고정·숨김·행높이)
                rowHeights.Clear(); grid.FrozenColumnCount = 0;
                grid.Columns[0].Header = numLabel; grid.Columns[1].Header = nameLabel; grid.Columns[2].Header = contentLabel;
                foreach (var c in grid.Columns) c.IsVisible = true;
                RebuildExtraColumns();
                // 남은 열을 창 너비에 맞춰 비율(star)로 배치 — 자연 너비(헤더·내용)에 비례해 공간 효율 배분
                for (int i = 0; i < grid.Columns.Count && i < ecol; i++)
                {
                    int c = Kc(i);
                    double headerW = HdrMin(ELbl(i));
                    double maxChars = 0; if (c >= 0) foreach (var xr in xrows) if (c < xr.Count) maxChars = Math.Max(maxChars, xr[c].Length);
                    double natural = Math.Clamp(Math.Max(headerW, maxChars * 12 + 24), 64, 480);
                    grid.Columns[i].MinWidth = headerW;   // 헤더가 안 잘리는 최소 폭
                    if (i == 2) contentFill = true;   // 내용 열은 FitContent가 남는 폭 채움
                    else grid.Columns[i].Width = new DataGridLength(natural);
                }
                Bind();
                RefreshColCombo(true);   // 새 시트 → 생성 대상 열 자동 선택 다시
                sheetMsg.Text = $"엑셀 불러옴 — {xrows.Count}행 · {keep.Count}열(이름 없는 열 제외).";
            }
            catch (Exception ex) { sheetMsg.Text = "오류:" + ex.Message; }
        };
        var exportX = new Button { Content = IconText("export", "엑셀 내보내기") };
        exportX.Click += async (_, _) =>
        {
            var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = "명단.xlsx", DefaultExtension = "xlsx" });
            if (f == null) return;
            try
            {
                var headers = new List<string> { numLabel, nameLabel, contentLabel };
                headers.AddRange(extraCols.Select(c => c.label));
                var outRows = rows.Where(r => r.Num.Length + r.Name.Length + r.Content.Length > 0 || extraCols.Any(c => r[c.id].Length > 0))
                    .Select(r => { var l = new List<string> { r.Num, r.Name, r.Content }; l.AddRange(extraCols.Select(c => r[c.id])); return (IReadOnlyList<string>)l; });
                Importer.WriteXlsxFull(f.Path.LocalPath, headers, outRows, Area().Key);
                sheetMsg.Text = "내보냄: " + f.Name;
            }
            catch (Exception ex) { sheetMsg.Text = "오류:" + ex.Message; }
        };

        // ── 우클릭 메뉴(파이썬 class_tab.py 기준): 열머리글 / 행머리글 / 셀 로 분리 ──
        string GetCell(RowVm r, int di) => di == 0 ? r.Num : di == 1 ? r.Name : di == 2 ? r.Content : ((di - CoreCols) is var e2 && e2 >= 0 && e2 < extraCols.Count ? r[extraCols[e2].id] : "");
        string PathOf(int di) => di == 0 ? "Num" : di == 1 ? "Name" : di == 2 ? "Content"
            : ((di - CoreCols) is var ep && ep >= 0 && ep < extraCols.Count ? "[" + extraCols[ep].id + "]" : "");
        void MarkDirty(RowVm r, int di, string? oldText = null)
        {
            dirtyRows.Add(r);
            string p = PathOf(di);
            if (p.Length == 0) return;
            dirtyCells.Add((r, p));
            if (!baseText.ContainsKey((r, p))) baseText[(r, p)] = oldText ?? GetCell(r, di);
        }
        void SetCell(RowVm r, int di, string v) { MarkDirty(r, di); switch (di) { case 0: r.Num = v; break; case 1: r.Name = v; break; case 2: r.Content = v; break; default: int ei = di - CoreCols; if (ei >= 0 && ei < extraCols.Count) r[extraCols[ei].id] = v; break; } }
        // 표에 묶을 목록 — '수정한 행만' 이면 바뀐 행만 보여 준다(행 객체는 그대로라 저장·되돌리기는 전체 기준)
        void Bind()
        {
            grid.ItemsSource = null;
            grid.ItemsSource = onlyDirty ? new ObservableCollection<RowVm>(rows.Where(dirtyRows.Contains)) : rows;
            syncDirtyView?.Invoke();
        }
        void Refresh() { Bind(); }   // 행 번호 재정렬 + 표 갱신
        void RefreshKeep()   // Refresh + 선택 행·현재 열 복원(ItemsSource 재설정으로 선택이 1열로 튀던 문제)
        {
            var sel = grid.SelectedItems.Cast<RowVm>().ToList();
            var cur = grid.SelectedItem as RowVm; var col = grid.CurrentColumn;
            Refresh();
            Dispatcher.UIThread.Post(() =>
            {
                sel = sel.Where(rows.Contains).ToList();
                var first = cur != null && rows.Contains(cur) ? cur : sel.FirstOrDefault();
                if (first == null) return;
                grid.SelectedItem = first;
                foreach (var r in sel) if (!grid.SelectedItems.Contains(r)) grid.SelectedItems.Add(r);
                if (col != null && col.IsVisible && grid.Columns.Contains(col)) grid.CurrentColumn = col;
                grid.ScrollIntoView(first, col);
                grid.Focus();
            });
        }
        // 우클릭 지점 포착: 종류(열머리글/행머리글/셀) + 대상 행·열
        int VisualIndex(Visual v) { var p = v.GetVisualParent(); if (p == null) return -1; int i = 0; foreach (var c in p.GetVisualChildren()) { if (ReferenceEquals(c, v)) return i; i++; } return -1; }
        string ctxKind = ""; RowVm? ctxRow = null; int ctxRowIdx = -1, ctxColIdx = -1;
        grid.AddHandler(InputElement.PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            if (!e.GetCurrentPoint(grid).Properties.IsRightButtonPressed) return;
            var src = e.Source as Visual;
            ctxRow = src?.FindAncestorOfType<DataGridRow>()?.DataContext as RowVm;
            ctxRowIdx = ctxRow != null ? rows.IndexOf(ctxRow) : -1;
            var chdr = src?.FindAncestorOfType<DataGridColumnHeader>();
            var rhdr = src?.FindAncestorOfType<DataGridRowHeader>();
            var cell = src?.FindAncestorOfType<DataGridCell>();
            int vi = chdr != null ? VisualIndex(chdr) : (cell != null ? VisualIndex(cell) : -1);   // 보이는 열 기준
            var vis = grid.Columns.Where(c => c.IsVisible).ToList();
            ctxColIdx = vi >= 0 && vi < vis.Count ? grid.Columns.IndexOf(vis[vi]) : -1;             // → 실제 열 인덱스
            ctxKind = chdr != null ? "col" : rhdr != null ? "row" : cell != null ? "cell" : "";
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        int ContentCount() => 1 + extraCols.Count;   // '내용' 열 개수(첫 내용 + 추가)
        void InsertRow(int at) { PushUndo(); rows.Insert(Math.Clamp(at, 0, rows.Count), new RowVm()); Refresh(); }
        void InsertCol(int di)   // 파이썬: 자동 이름 '내용N', 위치는 FIXED 뒤로 클램프
        {
            PushUndo();
            extraSeq++; string id = "c" + extraSeq; string label = $"내용{ContentCount() + 1}";
            int ei = Math.Clamp(di - CoreCols, 0, extraCols.Count);
            extraCols.Insert(ei, (id, label)); RebuildExtraColumns();
        }
        void RenameCol(int di)
        {
            if (di < 0 || di >= grid.Columns.Count) return;
            string cur = grid.Columns[di].Header as string ?? "";
            ShowPrompt(grid, cur, "열 이름 변경", nn =>
            {
                PushUndo();
                grid.Columns[di].Header = nn; grid.Columns[di].MinWidth = HdrMin(nn);
                if (di == 0) numLabel = nn; else if (di == 1) nameLabel = nn; else if (di == 2) contentLabel = nn;
                else if (di >= CoreCols) { int ei = di - CoreCols; if (ei >= 0 && ei < extraCols.Count) extraCols[ei] = (extraCols[ei].id, nn); }
                RefreshColCombo(false);
            });
        }
        void DeleteCol(int di)   // 파이썬 remove_content_column: 내용 열 1개 이상 유지, 학번·이름 불가
        {
            if (di < Fixed) { sheetMsg.Text = "학번·이름 열은 삭제할 수 없습니다."; return; }
            if (ContentCount() <= 1) { sheetMsg.Text = "내용 열은 최소 1개 있어야 합니다."; return; }
            PushUndo();
            if (di == 2)   // 첫 내용 열 삭제 → 다음 내용 열을 첫 내용 열로 승격
            {
                var promote = extraCols[0];
                foreach (var r in rows) r.Content = r[promote.id];
                contentLabel = promote.label; grid.Columns[2].Header = contentLabel; extraCols.RemoveAt(0);
            }
            else { int ei = di - CoreCols; if (ei >= 0 && ei < extraCols.Count) extraCols.RemoveAt(ei); }
            RebuildExtraColumns(); Refresh();
        }

        // 열머리글 메뉴
        var miColRename = new MenuItem { Header = "이름 변경" };
        miColRename.Click += (_, _) => RenameCol(ctxColIdx);
        var miColLeft = new MenuItem { Header = IconText("arrow-left", "왼쪽에 열 삽입", 14) };
        miColLeft.Click += (_, _) => InsertCol(Math.Max(Fixed, ctxColIdx));
        var miColRight = new MenuItem { Header = IconText("arrow-right", "오른쪽에 열 삽입", 14) };
        miColRight.Click += (_, _) => InsertCol(Math.Max(Fixed, ctxColIdx + 1));
        var miColDel = new MenuItem { Header = "열 삭제" };
        miColDel.Click += (_, _) => DeleteCol(ctxColIdx);
        var miColHide = new MenuItem { Header = "열 숨기기" };
        miColHide.Click += (_, _) => { if (ctxColIdx >= 0 && ctxColIdx < grid.Columns.Count) { grid.Columns[ctxColIdx].IsVisible = false; UpdateHideMarkers(); Refresh(); SaveView(); } };
        var miColUnhide = new MenuItem { Header = "숨긴 열 모두 표시" };
        miColUnhide.Click += (_, _) => { foreach (var c in grid.Columns) c.IsVisible = true; UpdateHideMarkers(); Refresh(); SaveView(); };
        var miColFreeze = new MenuItem { Header = "여기까지 열 고정" };   // 엑셀식 틀 고정(가로 스크롤 시 왼쪽 유지)
        miColFreeze.Click += (_, _) => { if (ctxColIdx >= 0) { grid.FrozenColumnCount = Math.Clamp(ctxColIdx + 1, 1, grid.Columns.Count - 1); SaveView(); } };
        var miColUnfreeze = new MenuItem { Header = "열 고정 해제" };
        miColUnfreeze.Click += (_, _) => { grid.FrozenColumnCount = 0; SaveView(); };
        var miColFit = new MenuItem { Header = "창 너비에 맞추기(남는 폭 채우기)" };   // 내용 열을 직접 조절한 뒤 다시 자동 채우기로
        miColFit.Click += (_, _) => { contentFill = true; FitContent(); SaveView(); };
        var colItems = new Control[] { miColRename, miColLeft, miColRight, miColDel, new Separator(), miColFit, miColFreeze, miColUnfreeze, new Separator(), miColHide, miColUnhide };

        // 행머리글 메뉴
        var miRowAbove = new MenuItem { Header = IconText("arrow-up", "위에 행 삽입", 14) };
        miRowAbove.Click += (_, _) => InsertRow(ctxRowIdx >= 0 ? ctxRowIdx : rows.Count);
        var miRowBelow = new MenuItem { Header = IconText("down", "아래에 행 삽입", 14) };
        miRowBelow.Click += (_, _) => InsertRow(ctxRowIdx >= 0 ? ctxRowIdx + 1 : rows.Count);
        var miRowDel = new MenuItem { Header = "행 삭제" };
        miRowDel.Click += (_, _) =>
        {
            var sel = grid.SelectedItems.Cast<RowVm>().ToList();
            if (sel.Count == 0 && ctxRow != null) sel.Add(ctxRow);
            PushUndo();
            foreach (var r in sel) rows.Remove(r);
            if (rows.Count == 0) rows.Add(new RowVm());
            Refresh();
        };
        var miSelAll = new MenuItem { Header = "전체 선택" };
        miSelAll.Click += (_, _) => grid.SelectAll();
        var miClear = new MenuItem { Header = "전체 해제" };
        miClear.Click += (_, _) => grid.SelectedItems.Clear();
        var rowItems = new Control[] { miRowAbove, miRowBelow, miRowDel, new Separator(), miSelAll, miClear };

        // 셀 메뉴(파이썬: 내용 열이며 텍스트 있을 때만 '버리기')
        var reject = new MenuItem { Header = "이 표현 버리기(다음부터 안 나오게)", Icon = SgbIcon.Make("trash", 16, "#c62828") };
        reject.Click += (_, _) =>
        {
            if (ctxRow == null || ctxColIdx < 2) return;
            string t = GetCell(ctxRow, ctxColIdx).Trim(); if (t.Length == 0) return;
            _store.AddRejection(Area().Key, subject.IsVisible ? (subject.Text ?? "") : "", t);
            PushUndo(); SetCell(ctxRow, ctxColIdx, ""); Refresh(); sheetMsg.Text = "버림 — 다음 생성에서 회피합니다.";
        };
        var cellItems = new Control[] { reject };

        var menu = new ContextMenu();
        menu.Opening += (_, ce) =>
        {
            if (ctxKind == "col")
            {
                miColDel.IsEnabled = ctxColIdx >= Fixed && ContentCount() > 1;   // 파이썬 규칙
                miColUnhide.IsVisible = grid.Columns.Any(c => !c.IsVisible);     // 숨긴 열 있을 때만
                miColFit.IsVisible = ctxColIdx == 2;                             // 내용 열에서만
                bool frozen = grid.FrozenColumnCount > 0;
                miColFreeze.IsVisible = !frozen;                                 // 고정 중엔 '열 고정' 숨김
                miColUnfreeze.IsVisible = frozen;                               // 고정돼 있을 때만 해제 표시
                if (frozen)
                {
                    var names = grid.Columns.Take(grid.FrozenColumnCount).Select(c => c.Header as string ?? "").Where(s => s.Length > 0);
                    miColUnfreeze.Header = $"열 고정 해제 ({string.Join(", ", names)})";
                }
                menu.ItemsSource = colItems;
            }
            else if (ctxKind == "row") menu.ItemsSource = rowItems;
            else if (ctxKind == "cell" && ctxRow != null && ctxColIdx >= 2 && GetCell(ctxRow, ctxColIdx).Trim().Length > 0)
                menu.ItemsSource = cellItems;
            else ce.Cancel = true;   // 그 외(빈 셀·학번/이름 셀)엔 메뉴 없음
        };
        grid.ContextMenu = menu;

        // ── 엑셀식 키보드: Delete=선택 셀 비우기, Ctrl+V=붙여넣기(TSV) ──
        grid.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Delete && grid.SelectedItems.Count > 0)
            {
                var sel = grid.SelectedItems.Cast<RowVm>().ToList();
                int cc = grid.CurrentColumn != null ? grid.Columns.IndexOf(grid.CurrentColumn) : -1;
                PushUndo();
                if (selByRowHeader || cc < 0)   // 행 번호로 행 선택 → 행 내용 전체 비우기(엑셀 동일)
                    foreach (var r in sel) { r.Num = r.Name = r.Content = ""; foreach (var c in extraCols) r[c.id] = ""; }
                else                            // 셀 선택 → 현재 열의 선택 셀만 비우기(DataGrid는 셀 단위 선택 미지원)
                    foreach (var r in sel) SetCell(r, cc, "");
                RefreshKeep(); e.Handled = true;
            }
            else if (e.Key == Avalonia.Input.Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control) && grid.SelectedItems.Count > 0)
            {
                // 엑셀로 가져갈 수 있게 직접 복사 — 행 번호로 고른 행은 보이는 열 전체, 셀을 고른 경우는 그 열만
                var cb = TopLevel.GetTopLevel(grid)?.Clipboard; if (cb == null) return;
                var sel = rows.Where(grid.SelectedItems.Contains).ToList();   // 표에 보이는 순서대로
                int cc = grid.CurrentColumn != null ? grid.Columns.IndexOf(grid.CurrentColumn) : -1;
                var vis = Enumerable.Range(0, grid.Columns.Count).Where(i => grid.Columns[i].IsVisible).ToList();
                var table = selByRowHeader || cc < 0
                    ? sel.Select(r => vis.Select(i => GetCell(r, i)))
                    : sel.Select(r => new[] { GetCell(r, cc) }.AsEnumerable());
                await cb.SetTextAsync(ToClipboardTable(table));
                sheetMsg.Text = $"{sel.Count}행 복사했습니다(엑셀에 붙여넣기 가능).";
                e.Handled = true;
            }
            else if (e.Key == Avalonia.Input.Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                var cb = TopLevel.GetTopLevel(grid)?.Clipboard; if (cb == null) return;
                string txt = await cb.TryGetTextAsync() ?? ""; if (txt.Length == 0) return;
                // 붙여넣기 위치 = 현재 선택(맨 위 선택 행 × 현재 열). 우클릭 위치(ctxRow)는 지난 우클릭 값이 계속 남아 쓰지 않음.
                var selIdx = grid.SelectedItems.Cast<RowVm>().Select(r => rows.IndexOf(r)).Where(i => i >= 0).ToList();
                int startRow = selIdx.Count > 0 ? selIdx.Min() : 0;
                int startCol = grid.CurrentColumn != null ? Math.Max(0, grid.Columns.IndexOf(grid.CurrentColumn)) : 0;
                PushUndo();
                var table = ParseClipboardTable(txt);
                for (int i = 0; i < table.Count; i++)
                {
                    int ri = startRow + i; while (ri >= rows.Count) rows.Add(new RowVm());
                    var cells = table[i];
                    for (int j = 0; j < cells.Count; j++) { int cj = startCol + j; if (cj < grid.Columns.Count) SetCell(rows[ri], cj, cells[j]); }
                }
                RefreshKeep(); e.Handled = true;
            }
        };

        // ── 엑셀식 Ctrl+휠 = 시트 확대/축소(콘텐츠 줌: 폰트·열너비·행높이 비율) ──
        // RenderTransform 방식은 내부 스크롤뷰 좌표와 어긋나 스크롤이 이상했음 → 레이아웃 재계산 방식으로 교체.
        grid.AddHandler(InputElement.PointerWheelChangedEvent, (object? _, PointerWheelEventArgs e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            double target = Math.Clamp(zoom * (e.Delta.Y > 0 ? 1.1 : 1 / 1.1), 0.5, 2.5);
            double f = target / zoom; zoom = target;
            grid.FontSize = (double.IsNaN(grid.FontSize) ? 12.0 : grid.FontSize) * f;
            foreach (var col in grid.Columns)
            {
                double w = col.Width.IsAbsolute ? col.Width.Value : col.ActualWidth;
                if (w > 0) col.Width = new DataGridLength(Math.Max(20, w * f));
            }
            FitContent();
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        // ── 엑셀식 개별 행 높이 = 그 행의 행번호 라벨 하단 경계 드래그(행마다 따로) ──
        var rowResize = new Cursor(StandardCursorType.SizeNorthSouth);
        bool rowDragging = false; double dragStartY = 0, dragStartH = 0;
        DataGridRow? dragRow = null; RowVm? dragVm = null;
        const double edge = 4;
        grid.AddHandler(InputElement.PointerMovedEvent, (object? _, PointerEventArgs e) =>
        {
            if (rowDragging && dragRow != null)
            {
                double h = Math.Clamp(dragStartH + (e.GetPosition(grid).Y - dragStartY), 18, 400);
                dragRow.Height = h; if (dragVm != null) rowHeights[dragVm] = h;
                e.Handled = true; return;
            }
            var hdr = (e.Source as Visual)?.FindAncestorOfType<DataGridRowHeader>();
            grid.Cursor = (hdr != null && e.GetPosition(hdr).Y >= hdr.Bounds.Height - edge) ? rowResize : Cursor.Default;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        grid.AddHandler(InputElement.PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed) return;   // 좌클릭만 리사이즈
            var hdr = (e.Source as Visual)?.FindAncestorOfType<DataGridRowHeader>();
            if (hdr != null && e.GetPosition(hdr).Y >= hdr.Bounds.Height - edge)
            {
                dragRow = hdr.FindAncestorOfType<DataGridRow>();
                dragVm = dragRow?.DataContext as RowVm;
                dragStartH = dragRow?.Bounds.Height ?? 24;
                rowDragging = true; dragStartY = e.GetPosition(grid).Y; e.Pointer.Capture(grid); e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // 열 너비 드래그 시작 시 어느 열을 조절하는지 기록 — 머리글 오른쪽 경계 5px = 그 열, 왼쪽 경계 5px = 왼쪽 이웃 열(DataGrid 규칙)
        int resizingCol = -1;
        grid.AddHandler(InputElement.PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            resizingCol = -1;
            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed) return;
            var hdr = (e.Source as Visual)?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true);
            if (hdr == null) return;
            var headers = grid.GetVisualDescendants().OfType<DataGridColumnHeader>().Where(h => h.Content != null)
                .OrderBy(h => h.TranslatePoint(new Point(0, 0), grid)?.X ?? double.MaxValue).ToList();
            int k = headers.IndexOf(hdr); if (k < 0) return;
            double x = e.GetPosition(hdr).X;
            int target = x >= hdr.Bounds.Width - 5 ? k : (x <= 5 ? k - 1 : -1);
            var vis = grid.Columns.Where(c => c.IsVisible).ToList();
            if (target >= 0 && target < vis.Count) resizingCol = grid.Columns.IndexOf(vis[target]);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        grid.AddHandler(InputElement.PointerReleasedEvent, (object? _, PointerReleasedEventArgs e) =>
        {
            if (rowDragging) { rowDragging = false; dragRow = null; dragVm = null; e.Pointer.Capture(null); grid.Cursor = Cursor.Default; e.Handled = true; SaveView(); }
            // 열 머리글 경계 드래그(열 너비 조절) 끝 → 너비 즉시 저장(리사이즈 확정 후)
            else if ((e.Source as Visual)?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) != null)
                Dispatcher.UIThread.Post(() =>
                {
                    if (resizingCol == 2) contentFill = false;   // 내용 열 경계를 직접 끌었을 때만 채우기 해제(폭 차이로 추정하면 오판했음)
                    resizingCol = -1;
                    FitContent(); SaveView();   // 다른 열 조절이면 내용 열이 남는 폭 다시 채움
                });
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        // 열 머리글 더블클릭 = 이름 변경(엑셀식) — RenameCol로 contentLabel·추가열 라벨 동기화
        grid.DoubleTapped += (_, e) =>
        {
            if (e.Source is Avalonia.Visual vv && vv.FindAncestorOfType<DataGridColumnHeader>() is { } hdr)
            {
                int di = VisualIndex(hdr);
                if (di >= 0 && di < grid.Columns.Count) { RenameCol(di); e.Handled = true; }
            }
        };

        // 맞춤법 검사(선택 행 또는 입력) + 생성 대상 열
        var spellBtn = new Button { Content = "맞춤법 검사" };
        spellBtn.Click += async (_, _) => { string t = grid.SelectedItem is RowVm rr && rr.Content.Trim().Length > 0 ? rr.Content : (input.Text ?? "").Trim(); if (t.Length == 0) return; sheetMsg.Text = "네이버 맞춤법 검사 중…(온라인)"; var res = await Task.Run(() => Spellcheck.NaverSpellcheck(t)); sheetMsg.Text = res == null ? "맞춤법 검사 실패(오프라인/차단)." : $"교정: {res.Value.corrected} (오류 {res.Value.errata})"; };

        // ── 찾기·바꾸기(현재 시트 / 전체 학급) — 내용 열 대상 ──
        static int CountOccur(string s, string sub) { if (string.IsNullOrEmpty(sub)) return 0; int n = 0, i = 0; while ((i = s.IndexOf(sub, i, StringComparison.Ordinal)) >= 0) { n++; i += sub.Length; } return n; }
        int CountInSheet(string find) => rows.Sum(r => Enumerable.Range(2, Math.Max(0, grid.Columns.Count - 2)).Sum(di => CountOccur(GetCell(r, di), find)));
        int ReplaceInSheet(string find, string repl)   // 현재 시트(메모리) — 내용 열만
        {
            if (CountInSheet(find) > 0) PushUndo();
            int n = 0;
            foreach (var r in rows)
                for (int di = 2; di < grid.Columns.Count; di++)
                {
                    string cur = GetCell(r, di); int c = CountOccur(cur, find);
                    if (c > 0) { SetCell(r, di, cur.Replace(find, repl)); n += c; }
                }
            if (n > 0) Bind();
            return n;
        }
        int ReplaceAllClasses(string find, string repl)   // 전체 학급(디스크) — 현재 시트 저장 후 일괄
        {
            string area = Area().Key, cur = CurClass();
            if (cur.Length > 0 && cur != "＋")   // 현재 시트 미저장 편집 보존
                RosterData.WriteRowsExtended(_dataDir, area, cur, numLabel, nameLabel, contentLabel, extraCols,
                    rows.Select(r => (r.Num, r.Name, r.Content, (IReadOnlyList<string>)extraCols.Select(c => r[c.id]).ToList())));
            int n = 0;
            foreach (var klass in RosterData.ClassNames(_dataDir, area))
            {
                var (nl, ml, clbl, ext, rr) = RosterData.ReadRowsExtended(_dataDir, area, klass);
                int changed = 0;
                var newRows = new List<(string, string, string, IReadOnlyList<string>)>();
                foreach (var (num, name, content, ev) in rr)
                {
                    changed += CountOccur(content, find);
                    var ev2 = new List<string>();
                    foreach (var v in ev) { changed += CountOccur(v, find); ev2.Add(v.Replace(find, repl)); }
                    newRows.Add((num, name, content.Replace(find, repl), (IReadOnlyList<string>)ev2));
                }
                if (changed > 0) { RosterData.WriteRowsExtended(_dataDir, area, klass, nl, ml, clbl, ext, newRows); n += changed; }
            }
            if (n > 0) LoadRows();   // 현재 시트 새로고침
            return n;
        }
        var findBox = new TextBox { Watermark = "찾을 내용", Width = 200 };
        var replBox = new TextBox { Watermark = "바꿀 내용", Width = 200 };
        var frScope = new ComboBox { Width = 120 }; frScope.Items.Add("현재 시트"); frScope.Items.Add("전체 학급"); frScope.SelectedIndex = 0;
        var frMsg = new TextBlock { Foreground = Brush.Parse("#666"), TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
        var frCount = new Button { Content = "개수 확인" };
        frCount.Click += (_, _) => { string f = findBox.Text ?? ""; if (f.Length == 0) { frMsg.Text = "찾을 내용을 입력하세요."; return; } frMsg.Text = frScope.SelectedIndex == 0 ? $"현재 시트에서 {CountInSheet(f)}곳 발견." : "전체 학급 개수는 '모두 바꾸기'로 반영됩니다."; };
        var frDo = new Button { Content = "모두 바꾸기", FontWeight = FontWeight.Bold, Background = Brush.Parse("#4f46e5"), Foreground = Brushes.White };
        frDo.Click += (_, _) =>
        {
            string f = findBox.Text ?? ""; if (f.Length == 0) { frMsg.Text = "찾을 내용을 입력하세요."; return; }
            string rp = replBox.Text ?? "";
            int n = frScope.SelectedIndex == 0 ? ReplaceInSheet(f, rp) : ReplaceAllClasses(f, rp);
            frMsg.Text = frScope.SelectedIndex == 0 ? $"현재 시트에서 {n}곳 바꿨습니다." : $"전체 학급에서 {n}곳 바꿔 저장했습니다.";
        };
        var findBtn = new Button { Content = "찾기·바꾸기" };
        findBtn.Flyout = new Flyout { Content = new StackPanel { Spacing = 6, Margin = new Thickness(4), Children = {
            new TextBlock { Text = "찾기·바꾸기 (내용 열 대상)", FontWeight = FontWeight.SemiBold },
            findBox, replBox,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = "범위", VerticalAlignment = VerticalAlignment.Center }, frScope, frCount, frDo } },
            frMsg } } };
        // 학적(학생 레코드)이 있다고 판단되는 행 능동 판별 — 학번=숫자 / 이름=한글 2~5자
        static bool LooksLikeStudent(RowVm r)
        {
            string num = r.Num.Trim(), name = r.Name.Trim();
            bool numOk = num.Length > 0 && num.All(char.IsDigit);                       // 학번은 숫자
            bool nameOk = name.Length is >= 2 and <= 5 && name.All(Hangul.IsSyllable);  // 이름은 한글 2~5자
            return numOk || nameOk;
        }
        // 엑셀식 좌상단 코너 전체선택 버튼(라벨 없음) — 학적 있는 행만 선택
        var cornerCheck = new CheckBox { Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        bool cornerSync = false;
        cornerCheck.IsCheckedChanged += (_, _) =>
        {
            if (cornerSync) return;
            grid.SelectedItems.Clear();
            if (cornerCheck.IsChecked == true)
                foreach (var r in rows) if (LooksLikeStudent(r)) grid.SelectedItems.Add(r);
        };
        grid.SelectionChanged += (_, _) =>
        {
            cornerSync = true;
            var idRows = rows.Where(LooksLikeStudent).ToList();
            cornerCheck.IsChecked = idRows.Count > 0 && idRows.All(r => grid.SelectedItems.Contains(r));
            cornerSync = false;
        };
        var cornerBox = new Border
        {
            Width = 34, Height = 30, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(1, 1, 0, 0), Background = Brush.Parse("#eef0f3"), Child = cornerCheck,
        };
        ToolTip.SetTip(cornerBox, "학적(학번·이름) 있는 행 전체 선택/해제");

        // 레이아웃(파이썬 동일): 위 패널(입력·옵션) + 시트(학급탭줄 / 툴바 / 그리드)
        Control HRow(params Control[] cs) { var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }; foreach (var c in cs) p.Children.Add(c); return p; }
        Control Bar(Control left, Control right) { var d = new DockPanel(); d.Children.Add(Docked(right, Dock.Right)); d.Children.Add(left); return d; }
        var fsBtn = new Button { Content = IconText("maximize", "전체화면"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        // 생성 줄: 모드·버튼은 고정 폭, 상태 문구는 남는 폭에서 줄바꿈 → 창이 좁아도 버튼과 겹치지 않음
        var genRow = new DockPanel();
        genRow.Children.Add(Docked(HRow(mode, genBtn), Dock.Left));
        status.Margin = new Thickness(10, 0, 0, 0);
        genRow.Children.Add(status);
        var topPanel = new StackPanel { Spacing = 6, Children = {
            areaStrip,
            HRow(new TextBlock { Text = "과목", VerticalAlignment = VerticalAlignment.Center }, subject, genOpts, new Control { Width = 12 }, learnLabel),
            new TextBlock { Text = "입력 (키워드·관찰 메모)", Margin = new Thickness(0, 6, 0, 0) }, input, morphBox, complianceRow,
            HRow(legend, termBtn), genRow } };
        bool fs = false;
        fsBtn.Click += (_, _) => { fs = !fs; topPanel.IsVisible = !fs; fsBtn.Content = IconText("maximize", fs ? "원래대로" : "전체화면"); };

        sheetMsg.TextWrapping = TextWrapping.Wrap;
        Control MRow(double top, Control c) { c.Margin = new Thickness(0, top, 0, 0); return c; }

        // 시트 영역(파이썬 순서): 라벨 → 툴바(대상열 | 찾기·맞춤법·엑셀·저장) → 안내 → 학급 탭(＋ · 전체화면) → 그리드
        var sheetLabel = new TextBlock { Text = "학급 표 (학급 탭별 · 선택한 행에 채워짐 · 엑셀 가져오기/내보내기)", FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#444"), Margin = new Thickness(0, 12, 0, 6), TextWrapping = TextWrapping.Wrap };
        // 저장 전 바뀐 행만 모아 보기 — AI 로 채우면 저절로 켜지고, 저장하면 꺼진다
        var dirtyBtn = new Button();
        dirtyBtn.Click += (_, _) => { onlyDirty = !onlyDirty; Bind(); };
        syncDirtyView = () =>
        {
            dirtyBtn.IsEnabled = dirtyRows.Count > 0;
            dirtyBtn.Content = onlyDirty ? IconText("maximize", "전체 행 보기", 15)
                                         : IconText("edit", $"수정한 행만 ({dirtyRows.Count})", 15);
        };
        syncDirtyView();
        var toolbar = Bar(HRow(new TextBlock { Text = "생성 대상 열", VerticalAlignment = VerticalAlignment.Center }, colCombo), HRow(dirtyBtn, findBtn, spellBtn, importX, exportX, saveSheet));
        // 학급 탭: 가로 스크롤을 끄면 WrapPanel이 폭 제한을 받아 탭이 많아도 여러 줄로 감김(전체화면 버튼 밑으로 안 들어감)
        ScrollViewer.SetHorizontalScrollBarVisibility(classStrip, ScrollBarVisibility.Disabled);
        var classLeft = new DockPanel();
        classLeft.Children.Add(Docked(new TextBlock { Text = "학급", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, Dock.Left));
        classLeft.Children.Add(classStrip);
        var classRow = Bar(classLeft, fsBtn);

        var sheet = new DockPanel();
        sheet.Children.Add(Docked(sheetLabel, Dock.Top));
        sheet.Children.Add(Docked(toolbar, Dock.Top));
        sheet.Children.Add(Docked(MRow(6, classRow), Dock.Top));
        sheet.Children.Add(Docked(MRow(2, sheetMsg), Dock.Top));
        var gridHost = new Grid();   // 그리드 + 좌상단 코너 전체선택 오버레이(엑셀식)
        gridHost.Children.Add(grid);
        gridHost.Children.Add(cornerBox);
        sheet.Children.Add(MRow(4, gridHost));

        // 시트가 없으면(＋ 로 만들기 전) 표와 시트 버튼을 모두 끈다 — 예전: 빈 표에 입력·엑셀 불러오기가 돼 저장에서 막혔음
        refreshSheetEnabled = () =>
        {
            bool has = CurClass() is { Length: > 0 } c && c != "＋";
            toolbar.IsEnabled = has;
            gridHost.IsEnabled = has;
            genBtn.IsEnabled = has && !generating;
            cornerBox.IsVisible = has;
            if (!has) sheetMsg.Text = "시트가 없습니다 — 학급 탭의 ＋ 를 눌러 시트를 만들면 표와 버튼이 켜집니다.";
        };
        refreshSheetEnabled();

        var root = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
        root.Children.Add(Docked(topPanel, Dock.Top));
        root.Children.Add(sheet);
        return root;
    }

    private void RememberSubject(string subj)
    {
        if (subj.Length == 0) return;
        var list = (_settings.Get<string[]>("subjects") ?? Array.Empty<string>()).Where(s => s != subj).ToList();
        list.Insert(0, subj);
        _settings.Set("subjects", list.Take(5).ToArray());
    }

    private async Task UpdateMorphAsync(string text, TextBlock morph)
    {
        if (text.Trim().Length == 0) { morph.Inlines?.Clear(); return; }
        var terms = _glossary.AllTerms();
        try
        {
            var toks = await Task.Run(() => { EnsureKiwi(); return _kiwi!.Tokenize(text).ToList(); });
            UpdateMorphInlines(toks, terms, morph);
        }
        catch (Exception ex) { morph.Inlines?.Clear(); morph.Inlines?.Add(new Run { Text = "(형태소 분석 불가: " + ex.Message + ")", Foreground = Brushes.Gray }); }
    }

    private static void UpdateMorph(string text, TextBlock morph) { }

    private void UpdateMorphInlines(System.Collections.Generic.List<(string form, string tag)> toks, System.Collections.Generic.HashSet<string> terms, TextBlock morph)
    {
        morph.Inlines?.Clear();
        foreach (var (form, tag) in toks)
        {
            IBrush color;
            if (tag is "SL" or "SH" or "SW") color = Brush.Parse("#1565c0");             // 영문/한자
            else if (tag == "NNP" && !terms.Contains(form)) color = Brush.Parse("#e65100"); // 사전에 없는 고유어(오타·용어)
            else color = Brush.Parse("#999");                                             // 정상·조사
            morph.Inlines?.Add(new Run { Text = form + " ", Foreground = color });
        }
    }

    // ── 학습 모드 ─────────────────────────────────────────────────────────
    private Control BuildLearn()
    {
        var modelCombo = new ComboBox { Width = 320 };
        void LoadModels()
        {
            modelCombo.Items.Clear();
            foreach (var dir in new[] { _modelsDir, Path.Combine(AppDir, "models") })   // 다운로드 폴더 + exe 옆 동봉
                if (Directory.Exists(dir)) foreach (var f in Directory.GetFiles(dir, "*.gguf")) { var n = Path.GetFileName(f); if (!modelCombo.Items.Contains(n)) modelCombo.Items.Add(n); }
            var envG = Environment.GetEnvironmentVariable("SGB_GGUF");
            if (envG != null && File.Exists(envG) && !modelCombo.Items.Contains(Path.GetFileName(envG))) modelCombo.Items.Add(Path.GetFileName(envG));
            var act = _settings.Get<string>("active_model");
            if (act != null && modelCombo.Items.Contains(act)) modelCombo.SelectedItem = act; else if (modelCombo.ItemCount > 0) modelCombo.SelectedIndex = 0;
        }
        LoadModels();
        modelCombo.SelectionChanged += (_, _) => { if (modelCombo.SelectedItem is string m) _settings.Set("active_model", m); };
        var dl = new Button { Content = "모델 내려받기" };
        var status = new TextBlock { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };
        dl.Click += async (_, _) =>
        {
            dl.IsEnabled = false; string dest = Path.Combine(_modelsDir, Config.ModelFilename);
            try { await Downloader.DownloadModelAsync(Config.ModelUrl, dest, Config.ModelApproxBytes, (d, t) => Dispatcher.UIThread.Post(() => status.Text = $"내려받는 중… {d / 1024 / 1024}MB / {t / 1024 / 1024}MB")); status.Text = "완료."; LoadModels(); }
            catch (Exception ex) { status.Text = "오류: " + ex.Message; } finally { dl.IsEnabled = true; }
        };
        _learnStatus = new TextBlock { Text = $"학습 예시: 총 {_store.CountLearned()}건 (씨드 {_store.SeedCount()})", Foreground = Brushes.Gray };
        var backup = new Button { Content = "학습 백업" };
        backup.Click += async (_, _) => { var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = "saenggibu_backup.sqlite3" }); if (f == null) return; try { _store.Backup(f.Path.LocalPath); status.Text = "백업 완료."; } catch (Exception ex) { status.Text = "오류:" + ex.Message; } };
        var restore = new Button { Content = "학습 복원" };
        restore.Click += async (_, _) => { var f = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false }))?.FirstOrDefault(); if (f == null) return; try { int a = _store.ImportMerge(f.Path.LocalPath); status.Text = $"복원 {a}건."; _learnStatus.Text = $"학습 예시: 총 {_store.CountLearned()}건"; } catch (Exception ex) { status.Text = "오류:" + ex.Message; } };
        var list = new ListBox { Height = 200 };
        void Refresh() { list.Items.Clear(); foreach (var t in _glossary.AllTerms().OrderBy(x => x, StringComparer.Ordinal)) list.Items.Add(t); }
        Refresh();
        var edit = new TextBox { Watermark = "예) 아이오딘화 칼륨", Width = 240 };
        var add = new Button { Content = "추가" }; var del = new Button { Content = "선택 삭제" };
        add.Click += (_, _) => { if (_glossary.Add(edit.Text ?? "")) { edit.Text = ""; Refresh(); } };
        del.Click += (_, _) => { if (list.SelectedItem is string s && _glossary.Remove(s)) Refresh(); };
        Control HRow(params Control[] cs) { var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }; foreach (var c in cs) p.Children.Add(c); return p; }
        // ── 학습 후보 고르기: 시트·엑셀에서 셀 단위로 불러와 눈으로 확인하고, 체크한 문장만 학습 ──
        var cands = new ObservableCollection<CandVm>();
        var candGrid = new DataGrid
        {
            Height = 240, AutoGenerateColumns = false, IsReadOnly = false, CanUserResizeColumns = true,
            HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.All,
            ItemsSource = cands,
        };
        candGrid.Columns.Add(new DataGridCheckBoxColumn { Header = "학습", Binding = new Binding("Sel") { Mode = BindingMode.TwoWay }, Width = new DataGridLength(52) });
        candGrid.Columns.Add(new DataGridTextColumn { Header = "영역", Binding = new Binding("AreaTitle"), Width = new DataGridLength(120), IsReadOnly = true });
        candGrid.Columns.Add(new DataGridTextColumn { Header = "출처", Binding = new Binding("Source"), Width = new DataGridLength(170), IsReadOnly = true });
        candGrid.Columns.Add(new DataGridTextColumn { Header = "문장", Binding = new Binding("Text"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true });

        var areaPick = new ComboBox { Width = 150 };   // 엑셀로 불러온 문장을 어느 영역으로 학습할지
        foreach (var a in Prompts.Areas) areaPick.Items.Add(a.Title);
        areaPick.SelectedIndex = 0;

        HashSet<string> SeenKeys() => new(cands.Select(c => c.AreaKey + "\u0001" + c.Text));
        void AddCand(string areaKey, string areaTitle, string source, string? text, HashSet<string> seen, HashSet<string> rejected)
        {
            string t = (text ?? "").Trim();
            if (!LearnFilter.LooksLikeSentence(t)) return;                      // 숫자·학기·이름 같은 값 제외
            if (rejected.Contains(t) || _store.HasExample(areaKey, t)) return;  // 이미 학습했거나 버린 문장 제외
            if (!seen.Add(areaKey + "\u0001" + t)) return;
            cands.Add(new CandVm { AreaKey = areaKey, AreaTitle = areaTitle, Source = source, Text = t });
        }

        var fromSheets = new Button { Content = IconText("clipboard", "시트에서 불러오기", 15) };
        fromSheets.Click += (_, _) =>
        {
            cands.Clear();
            var seen = SeenKeys();
            foreach (var area in Prompts.Areas)
            {
                var rejected = new HashSet<string>(_store.RejectedTexts(area.Key, 1000));
                foreach (var klass in RosterData.ClassNames(_dataDir, area.Key))
                {
                    var (_, _, clbl, ext, rr) = RosterData.ReadRowsExtended(_dataDir, area.Key, klass);
                    foreach (var row in rr)
                    {
                        string who = row.name.Length > 0 ? row.name : row.num;
                        AddCand(area.Key, area.Title, klass + " · " + who + " · " + clbl, row.content, seen, rejected);
                        for (int i = 0; i < row.extraVals.Count && i < ext.Count; i++)
                            AddCand(area.Key, area.Title, klass + " · " + who + " · " + ext[i].label, row.extraVals[i], seen, rejected);
                    }
                }
            }
            status.Text = cands.Count > 0
                ? cands.Count + "건 불러옴 — 체크한 문장만 학습됩니다."
                : "새로 학습할 문장이 없습니다(이미 학습했거나 문장이 아님).";
        };

        var fromXlsx = new Button { Content = IconText("import", "엑셀에서 불러오기", 15) };
        fromXlsx.Click += async (_, _) =>
        {
            var f = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false }))?.FirstOrDefault();
            if (f == null) return;
            var area = Prompts.Areas[Math.Max(0, areaPick.SelectedIndex)];
            try
            {
                var (hdrs, xrows) = Importer.ParseXlsxFull(f.Path.LocalPath);   // 시트는 건드리지 않고 파일의 셀만 읽는다
                var seen = SeenKeys();
                var rejected = new HashSet<string>(_store.RejectedTexts(area.Key, 1000));
                int before = cands.Count;
                for (int r = 0; r < xrows.Count; r++)
                    for (int c = 0; c < xrows[r].Count; c++)
                    {
                        string col = c < hdrs.Count && hdrs[c].Length > 0 ? hdrs[c] : (c + 1) + "열";
                        AddCand(area.Key, area.Title, f.Name + " · " + (r + 1) + "행 " + col, xrows[r][c], seen, rejected);
                    }
                status.Text = (cands.Count - before) + "건 불러옴 — 영역 " + area.Title + "으로 학습됩니다. 체크한 문장만 반영돼요.";
            }
            catch (Exception ex) { status.Text = "오류: " + ex.Message; }
        };

        void Recheck() { candGrid.ItemsSource = null; candGrid.ItemsSource = cands; }
        var checkAll = new Button { Content = "전체 선택" };
        checkAll.Click += (_, _) => { foreach (var c in cands) c.Sel = true; Recheck(); };
        var uncheckAll = new Button { Content = "전체 해제" };
        uncheckAll.Click += (_, _) => { foreach (var c in cands) c.Sel = false; Recheck(); };
        var clearCands = new Button { Content = "목록 비우기" };
        clearCands.Click += (_, _) => { cands.Clear(); status.Text = ""; };
        var llmChk = new CheckBox { Content = "언어 모델로 한 번 더 걸러내기", VerticalAlignment = VerticalAlignment.Center };

        var learnSel = new Button { Content = IconText("check", "선택한 문장 학습", 15, "#ffffff"), FontWeight = FontWeight.Bold, Background = Brush.Parse("#2e7d32"), Foreground = Brushes.White };
        learnSel.Click += async (_, _) =>
        {
            var picked = cands.Where(c => c.Sel).ToList();
            if (picked.Count == 0) { status.Text = "학습할 문장을 체크하세요."; return; }
            learnSel.IsEnabled = false;
            try
            {
                int dropped = 0;
                if (llmChk.IsChecked == true)
                {
                    status.Text = picked.Count + "건 검토 중…(언어 모델, 첫 실행은 모델 로딩으로 수십 초)";
                    var keep = await Task.Run(() =>
                    {
                        try { EnsureEngines(); } catch { return picked; }   // 모델 없으면 고른 그대로
                        return picked.Where(c => LearnFilter.IsRecordSentence(_engine!, c.AreaTitle, c.Text) != false).ToList();
                    });
                    dropped = picked.Count - keep.Count;
                    picked = keep;
                }
                else status.Text = picked.Count + "건 학습 중…";
                var kws = await Task.Run(() => picked.Select(c => LearnKeywords(c.Text)).ToList());
                int learned = 0;
                for (int i = 0; i < picked.Count; i++)
                    if (_store.AddExampleIfNew(picked[i].AreaKey, "", kws[i], picked[i].Text)) learned++;
                foreach (var c in picked) cands.Remove(c);
                status.Text = learned + "건 학습" + (dropped > 0 ? " · " + dropped + "건은 생기부 문장이 아니라 제외" : "") + ".";
                _learnStatus.Text = "학습 예시: 총 " + _store.CountLearned() + "건 (씨드 " + _store.SeedCount() + ")";
            }
            catch (Exception ex) { status.Text = "오류: " + ex.Message; }
            finally { learnSel.IsEnabled = true; }
        };

        return Pad(new StackPanel { Spacing = 10 }.With(new Control[] {
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
                { SgbIcon.Make("book", 18), new TextBlock { Text = "학습 모드", FontSize = 16, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center } } },
            HRow(new TextBlock { Text = "기본 모델", VerticalAlignment = VerticalAlignment.Center }, modelCombo, dl),
            _learnStatus, HRow(backup, restore),
            new TextBlock { Text = "학습할 문장 고르기", FontWeight = FontWeight.Bold, Margin = new Thickness(0, 8, 0, 0) },
            new TextBlock { Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap, Text =
                "시트의 '저장'은 저장만 합니다. 학습은 여기서 체크한 문장만 반영돼요.\n" +
                "· 시트에서 불러오기 — 모든 영역·학급 시트의 내용 칸을 셀 단위로 훑어 옵니다.\n" +
                "· 엑셀에서 불러오기 — 정해진 양식은 없습니다. 파일의 모든 셀을 읽어 문장처럼 보이는 것(15자 이상·한글 8자 이상·띄어쓰기 있음)만 골라 오고, 학급 시트는 건드리지 않아요. 불러온 문장은 옆에서 고른 '엑셀 학습 영역'으로 학습됩니다.\n" +
                "· 이미 학습했거나 전에 버린 문장은 목록에 올라오지 않아요. 체크를 켠 채 '선택한 문장 학습'을 누르면 그 문장만 학습합니다." },
            HRow(fromSheets, fromXlsx, new TextBlock { Text = "엑셀 학습 영역", VerticalAlignment = VerticalAlignment.Center }, areaPick),
            candGrid,
            HRow(checkAll, uncheckAll, clearCands, llmChk, learnSel),
            new TextBlock { Text = "등록 용어(변형 시 철자 보존)", FontWeight = FontWeight.Bold, Margin = new Thickness(0,8,0,0) },
            list, HRow(edit, add, del), status }));
    }

    // ── 메모 탭 = 수업 메모 도구 설정(자동 실행 + 팝업 단축키) ──
    private Control BuildMemo()
    {
        var status = new TextBlock { Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };

        var chk = new CheckBox { Content = "부팅 시 수업 메모 도구 자동 실행" };
        if (!OperatingSystem.IsWindows()) chk.IsEnabled = false;
        else
        {
            chk.IsChecked = Autostart.IsRegistered();
            chk.IsCheckedChanged += (_, _) =>
            {
                if (!OperatingSystem.IsWindows()) return;
                if (chk.IsChecked == true)
                {
                    var exe = Autostart.FindMemoExe();
                    if (exe == null) { status.Text = "수업메모.exe를 찾을 수 없습니다(메인 앱과 같은 폴더 필요)."; chk.IsChecked = false; return; }
                    Autostart.Register(exe); status.Text = "자동 실행 등록됨.";
                }
                else { Autostart.Unregister(); status.Text = "자동 실행 해제됨."; }
            };
        }

        string hk = _settings.Get<string>("quicknote_hotkey") ?? "Ctrl+Alt+M";
        var hkBtn = new Button { Content = hk, MinWidth = 150 };
        bool capturing = false;
        hkBtn.Click += (_, _) => { capturing = true; hkBtn.Content = "키 조합을 누르세요…"; hkBtn.Focus(); };
        hkBtn.KeyDown += (_, e) =>
        {
            if (!capturing) return;
            if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
            var combo = HotkeyString(e.KeyModifiers, e.Key);
            if (combo != null) { hk = combo; _settings.Set("quicknote_hotkey", hk); status.Text = $"단축키 '{hk}' 저장됨 — 메모 도구 재시작 시 적용."; }
            hkBtn.Content = hk; capturing = false; e.Handled = true;
        };

        var openBtn = new Button { Content = "지금 메모 열기" };
        openBtn.Click += (_, _) =>
        {
            status.Text = Autostart.LaunchMemo(popup: true) ? "메모 도구를 실행했습니다." : "메모 실행 파일을 찾을 수 없습니다(Memo 프로젝트 빌드 필요).";
        };

        // 메모 도구 제거(자료는 그대로) — 실수 방지로 한 번 더 확인받고, 제거 후엔 같은 버튼이 '다시 설치'가 된다
        var removeBtn = new Button();
        bool confirming = false;
        void PaintRemoveBtn()
        {
            bool gone = _settings.Get<bool>("memo_removed");
            removeBtn.Content = gone ? IconText("down", "메모 도구 다시 설치", 15)
                : confirming ? IconText("alert", "한 번 더 누르면 제거", 15, "#c62828")
                : IconText("trash", "메모 도구 제거", 15, "#c62828");
        }
        PaintRemoveBtn();
        if (!OperatingSystem.IsWindows()) removeBtn.IsEnabled = false;
        removeBtn.Click += (_, _) =>
        {
            if (!OperatingSystem.IsWindows()) return;
            if (_settings.Get<bool>("memo_removed"))
            {
                _settings.Set("memo_removed", false);
                status.Text = "메모 도구를 다시 설치하는 중…";
                Task.Run(() =>
                {
                    try { Autostart.InstallEmbeddedMemo(typeof(MainWindow).Assembly); } catch { }
                    Autostart.EnsureMemoInstalled();
                    Dispatcher.UIThread.Post(() =>
                    {
                        chk.IsChecked = Autostart.IsRegistered();
                        status.Text = Autostart.FindMemoExe() != null
                            ? "다시 설치했습니다 — 시작 메뉴에서 '수업 메모'로 찾을 수 있어요."
                            : "설치할 메모 파일이 없습니다(이 빌드에 동봉되지 않음).";
                    });
                });
            }
            else if (!confirming)
            {
                confirming = true;
                status.Text = "메모 도구만 지웁니다 — 학급 명단·학습 자료는 그대로 남습니다.";
            }
            else
            {
                Autostart.UninstallMemo();
                _settings.Set("memo_removed", true);
                confirming = false;
                chk.IsChecked = false;
                status.Text = "메모 도구를 제거했습니다(자료는 그대로). 작업 표시줄에 고정해 둔 아이콘은 직접 고정 해제해 주세요.";
            }
            PaintRemoveBtn();
        };

        Control Row(params Control[] cs) { var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center }; foreach (var c in cs) p.Children.Add(c); return p; }
        return Pad(new StackPanel { Spacing = 12 }.With(new Control[] {
            new TextBlock { Text = "수업 메모 도구", FontSize = 16, FontWeight = FontWeight.Bold },
            new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, Text =
                "트레이에 상주하며 수업 중 관찰을 팝업 단축키로 빠르게 학급 명단에 누적합니다(모델 불필요). 저장 시 기존 학생은 내용에 이어붙이고, 없으면 행을 삽입합니다.\n" +
                "작업 표시줄에 고정: 시작 메뉴에서 '수업 메모'를 검색 → 우클릭 → '작업 표시줄에 고정'. 고정한 아이콘을 누르면 메모 창이 바로 뜹니다." },
            chk,
            Row(new TextBlock { Text = "팝업 단축키", VerticalAlignment = VerticalAlignment.Center }, hkBtn, new TextBlock { Text = "(버튼 클릭 후 원하는 조합 누르기)", Foreground = Brushes.Gray, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }),
            Row(openBtn, removeBtn),
            OperatingSystem.IsWindows() ? new Panel() : new TextBlock { Text = "자동 실행·전역 단축키는 Windows에서 동작합니다.", Foreground = Brushes.Gray, FontSize = 12 },
            status,
        }));
    }

    // KeyModifiers+Key → "Ctrl+Alt+M" (조합키 최소 1 + 본키 필수). 지원 안 하면 null.
    private static string? HotkeyString(KeyModifiers mods, Key key)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (mods.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (mods.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (mods.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        string? k = null;
        if (key >= Key.A && key <= Key.Z) k = key.ToString();
        else if (key >= Key.D0 && key <= Key.D9) k = ((char)('0' + (key - Key.D0))).ToString();
        else if (key >= Key.F1 && key <= Key.F12) k = key.ToString();
        if (k == null || parts.Count == 0) return null;
        parts.Add(k);
        return string.Join("+", parts);
    }

    private Control BuildProcess() => Pad(new StackPanel { Spacing = 12 }.With(new Control[] {
        new TextBlock { Text = "과정 안내", FontSize = 16, FontWeight = FontWeight.Bold },
        new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
            "① 입력 →  ② 형태소 분석(Kiwi)으로 보존 명사 파악 →  ③ 오프라인 언어모델이 표현 변경 →  " +
            "④ 검증(용어 보존·비문·유사도·규정) →  ⑤ 부족분 사전·어순 보충 →  ⑥ 체크한 행에 채움 → 시트 저장 시 학습 반영.\n\n" +
            "모든 처리는 인터넷 없이 내 PC에서. 학생 정보는 외부로 나가지 않습니다(모델 다운로드·선택적 맞춤법 검사 제외)." } }));

    private static Control Pad(Control c) => new ScrollViewer { Content = new Border { Padding = new Thickness(18), Child = c } };

    // 배포: exe 옆(ProcessPath 폴더)에서 동봉 파일을 찾는다. single-file 배포에서도 실제 exe 위치.
    private static string AppDir => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    // Kiwi 모델이 다 갖춰졌는지 — cong.mdl(언어 모델) + sj.morph(형태소 사전) 둘 다 있어야 kiwi_init 이 뜬다.
    // (예전: cong.mdl 만 보고 판단 → sj.morph 빠진 묶음을 받아 두고도 '있음'으로 쳐서 분석이 계속 실패)
    private static bool KiwiModelReady(string dir) =>
        File.Exists(Path.Combine(dir, "cong.mdl")) && File.Exists(Path.Combine(dir, Config.KiwiMorphFile));

    // Kiwi 모델: env → 데이터 폴더(다운로드) → exe 옆(동봉). 없으면 데이터 폴더로 받는다.
    private string KiwiModelPath()
    {
        var env = Environment.GetEnvironmentVariable("SGB_KIWI_MODEL");
        if (!string.IsNullOrEmpty(env) && KiwiModelReady(env)) return env;
        var data = Path.Combine(_dataDir, Config.KiwiModelDir);
        if (KiwiModelReady(data)) return data;
        var bundled = Path.Combine(AppDir, Config.KiwiModelDir);
        if (KiwiModelReady(bundled)) return bundled;
        return data;   // 없음 → 여기로 다운로드
    }
    private void EnsureKiwi()
    {
        if (_kiwi != null) return;
        // 형태소 네이티브(kiwi.dll): exe 하나만 받는 배포(포털)에는 없으므로 데이터 폴더로 받아 두고 거기서도 찾게 한다
        KiwiNative.ExtraNativeDir = _dataDir;
        if (OperatingSystem.IsWindows()
            && !File.Exists(Path.Combine(AppDir, Config.KiwiDllName))
            && !File.Exists(Path.Combine(_dataDir, Config.KiwiDllName)))
        {
            Dispatcher.UIThread.Post(() => { if (_learnStatus != null) _learnStatus.Text = "형태소 분석기 내려받는 중…"; });
            Downloader.DownloadZipEntryAsync(Config.KiwiDllUrl, Config.KiwiDllName,
                Path.Combine(_dataDir, Config.KiwiDllName), Config.KiwiDllApproxBytes).GetAwaiter().GetResult();
        }
        var path = KiwiModelPath();
        if (!KiwiModelReady(path))   // 없거나 불완전하면 우리 저장소에서 받아 해제(형태소 모델 약 100MB)
        {
            Dispatcher.UIThread.Post(() => { if (_learnStatus != null) _learnStatus.Text = "형태소 모델(85MB) 내려받는 중…"; });
            Downloader.DownloadZipToDirAsync(Config.KiwiModelUrl, path, Config.KiwiMorphFile, Config.KiwiModelApproxBytes).GetAwaiter().GetResult();
            Dispatcher.UIThread.Post(() => { if (_learnStatus != null) _learnStatus.Text = $"학습 예시: 총 {_store.CountLearned()}건"; });
        }
        _kiwi = new KiwiNative(path);
    }

    // GGUF: env → 다운로드 폴더(_modelsDir) → exe 옆 models/ 에서 active_model·기본·아무 gguf 순.
    private string ResolveGguf()
    {
        var env = Environment.GetEnvironmentVariable("SGB_GGUF");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        var act = _settings.Get<string>("active_model");
        foreach (var dir in new[] { _modelsDir, Path.Combine(AppDir, "models") })
        {
            if (!Directory.Exists(dir)) continue;
            if (act != null) { var p = Path.Combine(dir, act); if (File.Exists(p)) return p; }
            var def = Path.Combine(dir, Config.ModelFilename); if (File.Exists(def)) return def;
            var any = Directory.GetFiles(dir, "*.gguf").FirstOrDefault(); if (any != null) return any;
        }
        return "";
    }
    private void EnsureEngines()
    {
        EnsureKiwi();
        string gguf = ResolveGguf();
        if (gguf.Length == 0) throw new InvalidOperationException("모델 없음 — 학습 모드에서 내려받거나 SGB_GGUF 설정");
        _engine ??= new LlamaEngine(gguf);
    }

    private static string DataDir()
    {
        var env = Environment.GetEnvironmentVariable("SGB_DATA");
        if (!string.IsNullOrEmpty(env)) return env;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, OperatingSystem.IsWindows() ? "SaenggibuHelper" : "saenggibu-helper");
    }
}

internal static class PanelExt
{
    public static T With<T>(this T panel, Control[] children) where T : Panel
    { foreach (var c in children) panel.Children.Add(c); return panel; }
}
