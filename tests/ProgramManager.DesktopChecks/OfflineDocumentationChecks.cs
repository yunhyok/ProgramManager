using System.Reflection;
using ProgramManager;
using ProgramManager.Core;

internal static class OfflineDocumentationChecks
{
    public static void Run(string root)
    {
        var source = "<h1 align=\"center\">HTML 안내</h1>\n\n<p>설명 <strong>강조</strong></p>\n\n| 항목 | 값 |\n| --- | --- |\n| 표시 | 정상 |\n\n- **목록**\n\n<script>document.title='FAILED'</script>\n<img src=\"https://example.invalid/image\" onerror=\"document.title='FAILED'\" alt=\"그림\">\n\n```html\n<b>코드 예제</b>\n```";
        Check(source, "fixture");
        var realReadme = Environment.GetEnvironmentVariable("PROGRAM_MANAGER_DOCS_README");
        if (!string.IsNullOrWhiteSpace(realReadme)) Check(File.ReadAllText(realReadme), "real-readme");

        void Check(string markdown, string name)
        {
            var app = new CatalogApp { Id = "documentation", Name = "설명 표시 확인", Description = "오프라인 설명", Releases = [new AppRelease { Version = "1.0", Notes = "<p>릴리스 <b>강조</b></p>" }] };
            var render = typeof(CatalogStore).GetMethod("RenderDocumentation", BindingFlags.Static | BindingFlags.NonPublic)!;
            var bytes = (byte[])render.Invoke(null, new object[] { app, markdown })!;
            var path = Path.Combine(root, "offline-" + name + ".html"); File.WriteAllBytes(path, bytes);
            using var owner = new Form();
            using var timer = new System.Windows.Forms.Timer { Interval = 25 };
            var deadline = DateTime.UtcNow.AddSeconds(20);
            Exception? error = null; var checkedDocument = false;
            timer.Tick += (_, _) =>
            {
                var dialog = Application.OpenForms.Cast<Form>().LastOrDefault(f => f.Modal);
                if (dialog is null) return;
                try
                {
                    var browser = dialog.Controls.OfType<WebBrowser>().Single();
                    if (browser.ReadyState != WebBrowserReadyState.Complete)
                    { if (DateTime.UtcNow >= deadline) throw new TimeoutException("Offline HTML viewer did not load"); return; }
                    timer.Stop();
                    var document = browser.Document!;
                    Assert(document.GetElementsByTagName("script").Count == 0 && document.GetElementsByTagName("img").Count == 0 && document.GetElementsByTagName("iframe").Count == 0, "viewer contains no active or remote resource elements");
                    Assert(document.GetElementsByTagName("table").Count > 0 && document.GetElementsByTagName("li").Count > 0 && document.GetElementsByTagName("strong").Count > 0, "actual viewer renders tables, lists and emphasis");
                    if (name == "fixture")
                    {
                        Assert(document.GetElementsByTagName("h3")[0]?.InnerText == "HTML 안내", "raw HTML heading is rendered, not exposed as tag text");
                        Assert(document.GetElementsByTagName("pre")[0]?.InnerText?.Contains("<b>코드 예제</b>") == true, "intentional HTML code examples stay literal");
                    }
                    Assert(document.GetElementsByTagName("html")[0]!.ScrollRectangle.Width <= browser.ClientSize.Width + 2, "scaled document fits the viewer width");
                    dialog.ClientSize = new Size(dialog.ClientSize.Width * 3 / 4, dialog.ClientSize.Height);
                    dialog.PerformLayout(); Application.DoEvents();
                    Assert(document.GetElementsByTagName("html")[0]!.ScrollRectangle.Width <= browser.ClientSize.Width + 2, "resized document wraps within the viewer width");
                    var output = Environment.GetEnvironmentVariable("PROGRAM_MANAGER_DOCS_ARTIFACTS");
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        Directory.CreateDirectory(output); File.WriteAllBytes(Path.Combine(output, name + ".html"), bytes);
                        using var image = new Bitmap(dialog.Width, dialog.Height);
                        dialog.DrawToBitmap(image, new Rectangle(Point.Empty, dialog.Size)); image.Save(Path.Combine(output, name + ".png"));
                    }
                    checkedDocument = true;
                }
                catch (Exception ex) { error = ex; }
                dialog.Close();
            };
            timer.Start(); Dialogs.ShowHtml(owner, path); timer.Stop();
            if (error != null) throw error;
            Assert(checkedDocument, "offline explanation was inspected in the production viewer");
        }
        Console.WriteLine("PASS: production offline HTML viewer renders mixed HTML/Markdown, preserves code examples and omits active content");
        Paths(root);
    }

    // The help page is in the program folder and descriptions are in the data folder under the user's profile.
    // Either can have letters outside ASCII in its path, most often a Korean account name.
    private static void Paths(string root)
    {
        foreach (var folder in new[] { "plain folder", "사용자 문서" })
        {
            var directory = Path.Combine(root, folder);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, folder == "plain folder" ? "page.html" : "설명.html");
            var lines = string.Concat(Enumerable.Range(0, 80).Select(i => "<p>줄 " + i + "</p>"));
            File.WriteAllText(path, "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>경로 확인</title></head><body><h1 id=\"top\">한글 제목</h1>"
                + "<p><a id=\"jump\" href=\"#end\">끝으로</a> <a id=\"out\" href=\"https://example.invalid/\">밖으로</a></p><table><tr><td>표</td></tr></table>"
                + lines + "<h2 id=\"end\">끝</h2>" + lines + "</body></html>", new System.Text.UTF8Encoding(false));

            Show(path, "end", browser => Loaded(browser) && Scrolled(browser) > 0, folder + ": the page opens at the requested section");

            var step = 0; var waitUntil = DateTime.MinValue;
            Show(path, "", browser =>
            {
                if (!Loaded(browser)) return false;
                var document = browser.Document!;
                if (step == 0)
                {
                    Assert(document.GetElementById("top")!.InnerText == "한글 제목" && document.GetElementsByTagName("table").Count == 1, folder + ": the page text is shown as written");
                    Assert(Scrolled(browser) == 0, folder + ": the page opens at its top without a section");
                    document.GetElementById("jump")!.InvokeMember("click");
                    step = 1;
                }
                else if (step == 1 && Scrolled(browser) > 0)
                {
                    document.GetElementById("out")!.InvokeMember("click");
                    waitUntil = DateTime.UtcNow.AddMilliseconds(700);
                    step = 2;
                }
                // A link that leaves the page is refused, so the page is still there after the browser had time to follow it.
                return step == 2 && DateTime.UtcNow >= waitUntil && document.GetElementById("end") != null && Scrolled(browser) > 0;
            }, folder + ": a link inside the page moves within it and a link out of it is refused");
        }
        Console.WriteLine("PASS: the viewer opens pages, sections and in-page links under plain paths and under paths with Korean letters");
    }

    private static bool Loaded(WebBrowser browser) => browser.ReadyState == WebBrowserReadyState.Complete && browser.Document?.GetElementById("end") != null;

    private static int Scrolled(WebBrowser browser)
    {
        var document = browser.Document!;
        var html = document.GetElementsByTagName("html");
        return Math.Max(document.Body?.ScrollTop ?? 0, html.Count > 0 && html[0] is { } element ? element.ScrollTop : 0);
    }

    // Opens the production viewer and inspects it on every timer tick until the inspection succeeds or 20 seconds pass.
    private static void Show(string path, string section, Func<WebBrowser, bool> inspect, string expectation)
    {
        using var owner = new Form();
        using var timer = new System.Windows.Forms.Timer { Interval = 25 };
        var deadline = DateTime.UtcNow.AddSeconds(20);
        Exception? error = null; var met = false;
        timer.Tick += (_, _) =>
        {
            var dialog = Application.OpenForms.Cast<Form>().LastOrDefault(f => f.Modal);
            if (dialog is null) return;
            try
            {
                met = inspect(dialog.Controls.OfType<WebBrowser>().Single());
                if (!met && DateTime.UtcNow < deadline) return;
            }
            catch (Exception ex) { error = ex; }
            timer.Stop(); dialog.Close();
        };
        timer.Start(); Dialogs.ShowHtml(owner, path, section); timer.Stop();
        if (error != null) throw error;
        Assert(met, expectation);
    }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
