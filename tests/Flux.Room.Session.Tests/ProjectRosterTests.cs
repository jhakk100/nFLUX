using Flux.Core;
using System.Text.Json.Nodes;
internal static class ProjectRosterTests
{
    public static void Run(string root)
    {
        var path=Path.Combine(root,"project-roster.json");
        var svc=new FluxService(path);
        var personal=svc.Snapshot().Projects[0];
        Check(personal.IsPersonal&&svc.ProjectRoster(personal.Id).Children.Length==0,"personal session excluded");
        var a=svc.CreateProject("A");var b=svc.CreateProject("개인 작업");
        var sa=svc.CreateSession(a,"model","FE-1");var sb=svc.CreateSession(b,"other","FE-1");
        var shared=svc.CreateSession(a,"shared","BE-1");svc.SetSessionShared(shared,true,userApproved:true);
        Check(!svc.ProjectRoster(b).IsPersonal && svc.ProjectRoster(b).Children.Single().SessionId==sb,"name not classification");
        Check(svc.ProjectRoster(a).Children.Select(c=>c.SessionId).SequenceEqual(new[]{sa,shared}),"exact same project across local/shared");
        svc.RenameSession(sa,"renamed","FE-2");
        Check(svc.ProjectRoster(a).Children[0].RoleTag=="FE-2"&&svc.ProjectRoster(a).Children[0].Title=="renamed","rename immediate");
        for(int i=0;i<10;i++)svc.CreateSession(a,"extra "+i);
        Check(svc.ProjectRoster(a).Children.Length==12&&svc.ProjectRoster(a).Children.All(c=>c.RoleTag!=null),"all >9 child sessions shown");
        var again=new FluxService(path);
        Check(again.ProjectRoster(a).Children.SequenceEqual(svc.ProjectRoster(a).Children)&&again.ProjectRoster(personal.Id).Children.Length==0,"reopen same actual roster");
        var node=JsonNode.Parse(File.ReadAllText(path))!;
        Check(node["SchemaVersion"]!.GetValue<int>()==4,"personal marker version");
        var bad=Path.Combine(root,"old-marker.json");node["SchemaVersion"]=3;File.WriteAllText(bad,node.ToJsonString());
        try{_=new FluxService(bad);throw new Exception("old marker accepted");}catch(IOException){}
        foreach(var p in node["State"]!["Projects"]!.AsArray())p!.AsObject().Remove("IsPersonal");
        var old=Path.Combine(root,"legacy-roster.json");File.WriteAllText(old,node.ToJsonString());
        // A missing child (e.g. from an imported/reconciled authorized source) must not appear.
        var oldChildren=node["State"]!["Sessions"]!.AsArray();oldChildren.Remove(oldChildren.Single(s=>s!["Id"]!.GetValue<string>()==sa.ToString()));
        File.WriteAllText(old,node.ToJsonString());
        var legacy=new FluxService(old);
        Check(legacy.ProjectRoster(personal.Id).IsPersonal&&!legacy.ProjectRoster(b).IsPersonal&&legacy.ProjectRoster(a).Children.All(c=>c.SessionId!=sa),"conservative legacy marker and absent child");
        Console.WriteLine("PASS exact project child roster create/rename/shared/absent/over-capacity/reopen and personal marker");
    }
    static void Check(bool ok,string label){if(!ok)throw new Exception(label);}
}
