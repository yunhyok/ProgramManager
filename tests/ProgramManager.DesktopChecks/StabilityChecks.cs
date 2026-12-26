using System.Reflection;
using ProgramManager;
using ProgramManager.Core;

// Faults that left the app unusable or cut a registered program off from its distributed app.
internal static class StabilityChecks
{
    public static void Run(string root)
    {
        Exit(root);
        SavedToken();
        RegisterAgain(root);
        Console.WriteLine("PASS: exit after the window closes; unusable saved GitHub token is a sign-in problem; registering a registered file again keeps its distributed-app link");
    }

    // Program.Main holds the window in a using statement, so it is disposed again after closing has already disposed it.
    private static void Exit(string root)
    {
        var state = new AppState(Path.Combine(root, "exit"));
        state.Settings.ManagerAutoCheck = state.Settings.AppAutoCheck = false;
        var form = new MainForm(state, false);
        _ = form.Handle; // The window exists without being shown, as when the app starts in the tray.
        typeof(MainForm).GetField("_quitting", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, true);
        form.Close();
        Assert(form.IsDisposed, "closing the main window disposes it");
        form.Dispose();
    }

    private static void SavedToken()
    {
        // A token with white space in it, text that is not protected data, and protected data of another account.
        foreach (var saved in new[] { Secrets.Protect("two words"), "not base64", Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }) })
        {
            try { GitHubCredentials.CreateAsync(new UserSettings { GitHubTokenProtected = saved }, CancellationToken.None).GetAwaiter().GetResult().Dispose(); }
            catch (InvalidOperationException) { continue; } // The kind of failure the host start treats as "check the GitHub sign-in".
            throw new InvalidOperationException("an unusable saved token must be reported as a sign-in problem");
        }
        GitHubCredentials.CreateAsync(new UserSettings { GitHubTokenProtected = Secrets.Protect("fixture-token") }, CancellationToken.None).GetAwaiter().GetResult().Dispose();
        GitHubCredentials.ValidateToken("fixture-token");
        foreach (var token in new[] { "two words", "line\nbreak", "tab\tinside" })
        {
            try { GitHubCredentials.ValidateToken(token); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("a token with white space must be refused before it is saved");
        }
    }

    private static void RegisterAgain(string root)
    {
        var folder = Path.Combine(root, "register-again");
        var state = new AppState(folder);
        var path = Path.Combine(folder, "Sample Tool.exe");
        File.WriteAllBytes(path, new byte[] { 0x4d, 0x5a }); // Registered test files are never executed.
        var linked = state.SaveProgram(new LocalProgram
        {
            Name = "Sample Tool", Path = path, InstalledVersion = "1.0", CatalogId = "sample-tool", HostFingerprint = new string('A', 64),
            InstalledPlatform = "win10-x64", InstallationKey = "CurrentUser|Registry64|Sample Tool"
        });
        // What "+ 프로그램 등록" or a dropped file saves: a new entry for the same file that knows nothing about the distributed app.
        var again = state.SaveProgram(new LocalProgram { Name = "My name for it", Path = path, InstalledVersion = "1.1", VersionConfirmed = true });
        Assert(state.Settings.Programs.Count == 1 && again.Id == linked.Id && again.Name == "My name for it" && again.InstalledVersion == "1.1" && again.VersionConfirmed, "registering a registered file again edits that entry");
        Assert(again.CatalogId == "sample-tool" && again.HostFingerprint == linked.HostFingerprint && again.InstalledPlatform == "win10-x64" && again.InstallationKey == linked.InstallationKey, "the entry keeps its link to the distributed app");
        var moved = state.SaveProgram(new LocalProgram { Id = linked.Id, Name = "My name for it", Path = path, InstalledVersion = "1.1" });
        Assert(moved.CatalogId.Length == 0 && moved.InstallationKey.Length == 0, "an edit of the entry itself still decides these fields");
    }

    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
