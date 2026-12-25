using Flux.Core;
using System.Text.Json.Nodes;

var temp = Path.Combine(AppContext.BaseDirectory, "workspaces-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    var statePath = Path.Combine(temp, "state.json");
    var firstFolder = Directory.CreateDirectory(Path.Combine(temp, "one")).FullName;
    var secondFolder = Directory.CreateDirectory(Path.Combine(temp, "two")).FullName;
    var file = Path.Combine(firstFolder, "untouched.txt");
    File.WriteAllText(file, "untouched");
    var service = new FluxService(statePath);
    var initial = service.Snapshot();
    var first = initial.Projects.Single().Id;
    var second = service.CreateProject("second", secondFolder);
    service.SetProjectFolder(first, firstFolder);
    Check(service.GetValidProjectFolder(first) == firstFolder && service.GetValidProjectFolder(second) == secondFolder,
        "independent workspace bindings");
    var snapshots = service.Snapshot();
    Check(snapshots.Projects.Single(p => p.Id == first).WorkspaceFolder == firstFolder, "display property");
    Check(snapshots.Sessions.Select(s => s.Id).SequenceEqual(initial.Sessions.Select(s => s.Id)), "session records unaffected");
    service = new FluxService(statePath);
    Check(service.GetValidProjectFolder(first) == firstFolder && service.GetValidProjectFolder(second) == secondFolder, "restart");
    var previous = File.ReadAllText(statePath);
    foreach (var bad in new[] { "", ".", "relative", Path.GetPathRoot(firstFolder)!, file, Path.Combine(temp, "absent"),
        firstFolder + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "two", "//server/share",
        @"\\server\share", "x\n" })
    {
        Reject(() => service.SetProjectFolder(first, bad));
        Check(File.ReadAllText(statePath) == previous, "invalid assignment changed state file");
    }
    Reject(() => service.CreateProject("invalid creation", file));
    Check(File.ReadAllText(statePath) == previous, "invalid creation changed state file");

    // Synthetic directory links only. Windows may require developer mode to create links.
    var symlink = Path.Combine(temp, "link");
    var nested = Directory.CreateDirectory(Path.Combine(secondFolder, "nested")).FullName;
    try
    {
        Directory.CreateSymbolicLink(symlink, secondFolder);
        Reject(() => service.SetProjectFolder(first, symlink));
        Reject(() => service.SetProjectFolder(first, Path.Combine(symlink, "nested")));
        Check(File.ReadAllText(statePath) == previous, "link assignment changed state");
        Directory.Delete(symlink);
        Console.WriteLine("PASS directory and ancestor link rejection");
    }
    catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP symlink creation privilege"); }
    catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x80070522)) { Console.WriteLine("SKIP Windows symlink creation privilege (1314)"); }

    // Missing saved path must remain visible, but never suggested.
    Directory.Move(secondFolder, secondFolder + "-moved");
    Check(service.GetValidProjectFolder(second) is null &&
        service.Snapshot().Projects.Single(p => p.Id == second).WorkspaceFolder == secondFolder, "stale binding retained");
    service = new FluxService(statePath);
    Check(service.GetValidProjectFolder(second) is null && service.Snapshot().Projects.Single(p => p.Id == second).WorkspaceFolder == secondFolder,
        "stale binding persisted");
    service.SetProjectFolder(second, null);
    Check(service.GetValidProjectFolder(second) is null && service.GetValidProjectFolder(first) == firstFolder, "clear only one project");
    Check(File.ReadAllText(file) == "untouched" && Directory.GetFiles(firstFolder).Length == 1, "workspace contents never changed");
    Console.WriteLine("PASS local workspace create/set/clear, invalid path, independent projects, stale path and restart");

    // Emulate the original schema1 without the optional field, retain projects/sessions.
    var json = JsonNode.Parse(File.ReadAllText(statePath))!;
    Check(json["SchemaVersion"]!.GetValue<int>() == 4, "new personal marker files use schema 4");
    json["SchemaVersion"] = 1;
    foreach (var session in json["State"]!["Sessions"]!.AsArray()) session!.AsObject().Remove("SamplingSeed");
    foreach (var project in json["State"]!["Projects"]!.AsArray()) { project!.AsObject().Remove("WorkspaceFolder"); project.AsObject().Remove("IsPersonal"); }
    var old = json.ToJsonString();
    File.WriteAllText(statePath, old);
    service = new FluxService(statePath);
    Check(service.Snapshot().Projects.All(p => p.WorkspaceFolder is null), "old schema default");
    Check(File.ReadAllText(statePath) == old, "old read does not rewrite");
    Check(Directory.GetFiles(temp, "state.json.v1-*.bak").Length == 0, "no backup until first write");
    service.SetProjectFolder(first, firstFolder);
    service = new FluxService(statePath);
    Check(service.GetValidProjectFolder(first) == firstFolder && service.Snapshot().Sessions.Select(s => s.Id).SequenceEqual(initial.Sessions.Select(s => s.Id)), "old schema retention");
    Check(JsonNode.Parse(File.ReadAllText(statePath))!["SchemaVersion"]!.GetValue<int>() == 4, "v1 migrated with personal workspace marker");
    var backups = Directory.GetFiles(temp, "state.json.v1-*.bak");
    Check(backups.Length == 1 && File.ReadAllText(backups[0]) == old, "exact original backup");
    if (!OperatingSystem.IsWindows())
        Check(File.GetUnixFileMode(backups[0]) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "private backup mode");
    service.SetProjectFolder(second, firstFolder);
    Check(Directory.GetFiles(temp, "state.json.v1-*.bak").Length == 1, "no repeated backup");
    Console.WriteLine("PASS legacy schema lazy migration, exact private backup, v2 reopen and preservation");

    var valid = File.ReadAllText(statePath);
    json = JsonNode.Parse(valid)!;
    json["State"]!["Projects"]![0]!.AsObject().Remove("WorkspaceFolder");
    var corrupt = json.ToJsonString();
    File.WriteAllText(statePath, corrupt);
    RejectLoad(statePath);
    Check(File.ReadAllText(statePath) == corrupt, "missing v2 field not erased");
    json = JsonNode.Parse(valid)!;
    json["State"]!["Projects"]![0]!["WorkspaceFolder"] = "relative-path";
    corrupt = json.ToJsonString();
    File.WriteAllText(statePath, corrupt);
    RejectLoad(statePath);
    Check(File.ReadAllText(statePath) == corrupt, "invalid v2 path not erased");
    Console.WriteLine("PASS invalid and missing schema 2 workspace data fail closed");
}
finally { Directory.Delete(temp, true); }

static void Check(bool ok, string message)
{ if (!ok) throw new Exception(message); }

static void Reject(Action action)
{
    try { action(); }
    catch (ArgumentException) { return; }
    throw new Exception("Invalid argument accepted");
}

static void RejectLoad(string path)
{
    try { _ = new FluxService(path); }
    catch (IOException) { return; }
    throw new Exception("Invalid state was accepted");
}
