using ProgramManager.Core;

/// <summary>How uninstall titles, shortcut names and setup file names reduce to the name of the product.</summary>
internal static class ProductNameChecks
{
    public static void Run()
    {
        void Clean(string value, string expected) => Equal(ProductNames.Clean(value), expected, "Clean(" + value + ")");
        void File(string value, string expected) => Equal(ProductNames.FromInstallerFile(value), expected, "FromInstallerFile(" + value + ")");

        // Inno Setup 6 default titles (NameAndVersion of the setup language) and the plain form of Inno Setup 7.
        Clean("My App version 1.2.3", "My App");
        Clean("My App 버전 1.2.3", "My App");
        Clean("My App Version 1.2", "My App");
        Clean("My App, версия 1.2.3", "My App");
        Clean("My App, verzió: 1.2.3", "My App");
        Clean("My App (wersja 1.2.3)", "My App");
        Clean("My App 1.2.3 sürümü", "My App");
        Clean("My App 1.2.3-versiya", "My App");
        Clean("My App バージョン 1.2.3", "My App");
        Clean("My App 版本 1.2.3", "My App");
        Clean("My App 1.2.3", "My App");
        Clean("My App v1.2.3", "My App");
        Clean("My App V1.2.3.4", "My App");
        Clean("My App 1.2.3-rc.1", "My App");
        Clean("My App 1.2.3beta", "My App");
        Clean("My App - 1.2.3", "My App");
        Clean("My App_1.2.3", "My App");
        Clean("My App: 1.2.3", "My App");
        Clean("My App ver 1.2", "My App");
        Clean("My App version 3", "My App");
        Clean("My App 버전 3", "My App");
        Clean("My App 1.2.3 build 45", "My App");
        Clean("  My App  ", "My App");
        // Marks that tell otherwise identical records apart.
        Clean("My App version 1.2.3 (64-bit)", "My App");
        Clean("My App 버전 1.2.3 (64비트)", "My App");
        Clean("My App version 1.2.3 (All users, 64-bit)", "My App");
        Clean("My App 버전 1.2.3 (현재 사용자)", "My App");
        Clean("My App (Current user)", "My App");
        Clean("My App [x64]", "My App");
        Clean("My App (64-bit) 1.2.3", "My App");
        Clean("My App 1.2.3 (x64) (Current user)", "My App");
        Clean("My App 1.2.3 x64", "My App");
        Clean("Example Editor (User)", "Example Editor");
        Clean("Example Browser (x64 en-US)", "Example Browser");
        Clean("Example Runtime 2015-2022 Redistributable (x64) - 14.38.33130", "Example Runtime 2015-2022 Redistributable");
        // What belongs to the name stays.
        Clean("My App", "My App");
        Clean("H264", "H264");
        Clean("Encoder H264", "Encoder H264");
        Clean("Notepad2", "Notepad2");
        Clean("Tool v2", "Tool v2");
        Clean("Driver 3", "Driver 3");
        Clean("Office 365", "Office 365");
        Clean("My App 2024", "My App 2024");
        Clean("Example CAD 2024 - English", "Example CAD 2024 - English");
        Clean("Foo Server 1.2.3", "Foo Server");
        Clean("Foo (Beta)", "Foo (Beta)");
        Clean("My App (Safe Mode)", "My App (Safe Mode)");
        Clean("MyAppVersion 1.2.3", "MyAppVersion");
        Clean("1.2.3", "");
        Clean("", "");
        Equal(ProductNames.Clean(null), "", "Clean(null)");

        Equal(ProductNames.Key("Sample Drop 버전 1.4.1"), "sampledrop", "Key with a Korean version word");
        Equal(ProductNames.Key("sample-drop"), "sampledrop", "Key of a repository name");
        Equal(ProductNames.Key("샘플 메모장 버전 0.23.1"), "샘플메모장", "Key of a Korean name");
        Equal(ProductNames.Key("MY APP (64-BIT)"), "myapp", "Key ignores case");

        File("MyApp-Setup-1.4.1.exe", "MyApp");
        File("MyAppSetup-1.4.1.exe", "MyApp");
        File("My.App.Setup.1.2.3.exe", "My App");
        File("Name-1.2.3-windows-x64-setup.exe", "Name");
        File("Name-v1.2.3-Setup-x64.exe", "Name");
        File("Name-Win10-x64-Setup.exe", "Name");
        File("Name_Setup_v1.2.3_win7.exe", "Name");
        File("Name-Setup-1.2.3-win7.exe", "Name");
        File("Name-1.2.3-rc.1-x64.msi", "Name");
        File("Name-1.2.3-beta-x64.exe", "Name");
        File("Name-1.2.3-preview.4.exe", "Name");
        File("Name-1.2.3-x86_64.exe", "Name");
        File("Name-Setup-20240115.exe", "Name");
        File("Name-64-bit-Setup.exe", "Name");
        File("Setup-Name-1.2.3.exe", "Name");
        File("Sample-Log-Viewer-Setup-1.2.3.exe", "Sample Log Viewer");
        File("media-setup-tool-Setup-1.0.0.exe", "media setup tool");
        File("Win-Tool-Setup.exe", "Win Tool");
        File("Name-v2-Setup.exe", "Name v2");
        File("Setup.exe", "");
        File("installer-x64.exe", "");
        File("", "");
        Equal(ProductNames.FromInstallerFile(null), "", "FromInstallerFile(null)");

        Equal(ProductNames.FromInstallerTitle("My App Setup"), "My App", "setup title");
        Equal(ProductNames.FromInstallerTitle("My App Installer"), "My App", "installer title");
        Equal(ProductNames.FromInstallerTitle("My App 설치 프로그램"), "My App", "Korean setup title");
        Equal(ProductNames.FromInstallerTitle("My App"), "My App", "plain title");
        Equal(ProductNames.FromInstallerTitle("Setup"), "", "title without a product");

        // Text that only resembles a decoration must be rejected quickly, not retried from every position.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var hostile in new[] { "A 1.2.3" + new string('a', 240) + "!", new string(' ', 120) + "x" + new string('-', 120) + "(", "(" + string.Concat(Enumerable.Repeat("x64 ", 60)) + "!", "A " + string.Concat(Enumerable.Repeat("1.", 120)) + "x!", "A 1.2" + string.Concat(Enumerable.Repeat(".a", 120)) + " !", "A 1.2.3" + new string('a', 5000) + "!" })
        {
            ProductNames.Key(hostile); ProductNames.FromInstallerFile(hostile + ".exe"); ProductNames.FromInstallerTitle(hostile);
        }
        if (watch.Elapsed > TimeSpan.FromSeconds(2)) throw new InvalidOperationException("ProductNames: hostile text took " + watch.Elapsed);
        Console.WriteLine("PASS: product names from uninstall titles (version words, marks), setup file names and setup titles");
    }

    private static void Equal(string actual, string expected, string what)
    {
        if (actual != expected) throw new InvalidOperationException($"ProductNames: {what} = \"{actual}\", expected \"{expected}\"");
    }
}
