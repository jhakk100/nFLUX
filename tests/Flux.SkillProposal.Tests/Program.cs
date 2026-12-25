using Flux.Core.Rooms;
using Flux.Core.Skills;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

internal static class Program
{
    private static readonly string Tick = new('\x60', 3);
    private static readonly Guid Speaker = Guid.NewGuid();
    private static readonly SkillInfo[] Registry =
    [
        new("pdf.read","Read PDF","",SkillRisk.LocalRead,true),
        new("pdf.create","Create PDF","",SkillRisk.LocalCreate,true),
        new("image.inspect","Inspect image","",SkillRisk.LocalRead,true),
        new("image.create","Create graphic","",SkillRisk.LocalCreate,true),
        new("web.read","Read public web","",SkillRisk.InternetRead,true),
        new("mcp.tools.list","List local tools","",SkillRisk.EngineCall,true)
    ];
    private static int passed;
    private static string Block(string json) => $"{Tick}nflux-skill\n{json}\n{Tick}";
    private static string Json(string id,string args="{}") =>
        "{\"skill\":\""+id+"\",\"description\":\"A suggested step, not executed.\",\"args\":"+args+"}";
    private static RoomMessage Message(string text, RoomMessageKind kind=RoomMessageKind.Member, int revision=3) =>
        new(Guid.NewGuid(),revision,"Model",kind,text,DateTimeOffset.UtcNow,Speaker);
    private static SkillProposalParseResult Parse(string text) => SkillProposalParser.Parse(Message(text),3,Registry);
    private static void Check(bool ok,string label)
    {
        if (!ok) throw new Exception("FAIL: "+label);
        passed++; Console.WriteLine("PASS: "+label);
    }
    private static void Reject(string label,string text,string? reason=null)
    {
        var result=Parse(text);
        Check(result.Status==SkillProposalStatus.Rejected && result.Proposal is null &&
            (reason is null || result.ReasonCode==reason),label+" (status="+result.Status+", reason="+result.ReasonCode+")");
    }
    private static void None(string text,string label) => Check(Parse(text).Status==SkillProposalStatus.None,label);
    public static int Main()
    {
        var valid=Block(Json("pdf.read","{\"startPage\":\"1\",\"endPage\":\"3\"}"));
        var source=Message("Please review.\n"+valid+"\nEnd.");
        var result=SkillProposalParser.Parse(source,3,Registry);
        var p=result.Proposal!;
        Check(result.Status==SkillProposalStatus.Ready && !p.UserApproved && p.Available && p.Risk==SkillRisk.LocalRead,"valid local proposal is only preview");
        Check(p.SkillId=="pdf.read" && p.Prefill["startPage"]=="1" && p.Prefill["endPage"]=="3"
            && p.RequiredUserFields.SequenceEqual(["path"]) && p.DisplayOnly.Count==0,"safe page prefill, user-selected file required");
        Check(p.SourceMessageId==source.Id && p.MemberId==Speaker && p.Revision==3 &&
            p.SourceSha256==Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.Content))).ToLowerInvariant(),"source provenance and hash exact");
        Check(p.Prefill.SetItem("startPage","2")["startPage"]=="2" && p.Prefill["startPage"]=="1","immutable prefill");
        Check(SkillProposalParser.Parse(Message(valid,RoomMessageKind.ModeratorProposal),3,Registry).Status==SkillProposalStatus.Ready,"moderator public proposal recognized");
        foreach(var kind in new[]{RoomMessageKind.User,RoomMessageKind.Decision,RoomMessageKind.System})
            Check(SkillProposalParser.Parse(Message(valid,kind),3,Registry).Status==SkillProposalStatus.None,"non-model "+kind+" ignored");
        Check(SkillProposalParser.Parse(Message(valid) with {MemberId=null},3,Registry).Status==SkillProposalStatus.None,"no member provenance ignored");
        Check(SkillProposalParser.Parse(Message(valid) with {MemberId=Guid.Empty},3,Registry).Status==SkillProposalStatus.None,"empty member provenance ignored");
        Check(SkillProposalParser.Parse(Message(valid) with {Id=Guid.Empty},3,Registry).Status==SkillProposalStatus.None,"empty message ID ignored");
        Check(SkillProposalParser.Parse(Message(valid,revision:2),3,Registry).Status==SkillProposalStatus.None,"stale revision ignored");
        Check(SkillProposalParser.Parse(Message(valid,revision:4),3,Registry).Status==SkillProposalStatus.None,"future revision ignored");

        None("ordinary text","ordinary text ignored");
        None("inline "+valid.Replace("\n"," ")+" prose","inline fence ignored");
        None(" "+valid,"indented opening ignored");
        None("> "+valid.Replace("\n","\n> "),"blockquote ignored");
        None(valid.Replace(Tick+"nflux-skill",Tick+"NFlux-skill"),"wrong case ignored");
        None(valid.Replace(Tick+"nflux-skill",Tick+"nflux-skill "),"trailing opening space ignored");
        None(Tick+"json\n"+valid+"\n"+Tick,"nested fenced example ignored");
        None("~~~~text\n"+valid+"\n~~~~","nested tilde-fenced example ignored");
        Check(Parse(Tick+"text\nexample\n"+Tick+"\n"+valid).Status==SkillProposalStatus.Ready,"standalone proposal after ordinary fenced code allowed");
        Check(Parse(valid.Replace("\n","\r\n")).Status==SkillProposalStatus.Ready,"CRLF standalone proposal allowed");
        Reject("multiple proposals reject whole message",valid+"\n"+valid,"multiple-proposals");
        Reject("malformed second proposal",valid+"\n"+Tick+"nflux-skill\n{}", "multiple-proposals");
        Reject("missing closing fence",Tick+"nflux-skill\n"+Json("pdf.read"),"unclosed-proposal");
        Reject("indented closing fence",valid[..^Tick.Length]+" "+Tick,"nested-or-malformed-fence");
        Reject("message length bounded",new string('x',8193),"message-too-large");
        Reject("proposal block bounded",Block("{\"skill\":\"pdf.read\",\"description\":\""+new string('x',6100)+"\",\"args\":{}}"),"proposal-too-large");
        Reject("description bound",Block("{\"skill\":\"pdf.read\",\"description\":\""+new string('x',501)+"\",\"args\":{}}"),"missing-or-invalid-field");
        Reject("description cannot be blank",Block("{\"skill\":\"pdf.read\",\"description\":\" \",\"args\":{}}"));
        Reject("root array",Block("[]"),"root-not-object");
        Reject("missing args",Block("{\"skill\":\"pdf.read\",\"description\":\"Try\"}"));
        Reject("invalid JSON",Block("{\"skill\":"));
        Reject("comments disallowed",Block("{/*comment*/\"skill\":\"pdf.read\",\"description\":\"x\",\"args\":{}}"),"invalid-json");
        Reject("trailing comma disallowed",Block("{\"skill\":\"pdf.read\",\"description\":\"x\",\"args\":{},}"),"invalid-json");
        Reject("duplicate root key",Block("{\"skill\":\"pdf.read\",\"skill\":\"pdf.create\",\"description\":\"x\",\"args\":{}}"),"duplicate-field");
        Reject("escaped duplicate root key",Block("{\"skill\":\"pdf.read\",\"\\u0073kill\":\"pdf.create\",\"description\":\"x\",\"args\":{}}"),"duplicate-field");
        Reject("duplicate argument names",Block(Json("pdf.read","{\"startPage\":\"1\",\"startPage\":\"2\"}")),"duplicate-or-too-many-args");
        Reject("numeric arg not string",Block(Json("pdf.read","{\"startPage\":1}")),"arg-must-be-string");
        Reject("nested object arg",Block(Json("pdf.read","{\"startPage\":{\"page\":\"1\"}}")),"arg-must-be-string");
        Reject("array arg",Block(Json("pdf.read","{\"startPage\":[\"1\"]}")),"arg-must-be-string");
        Reject("approval field forbidden",Block("{\"skill\":\"pdf.read\",\"description\":\"x\",\"args\":{},\"UserApproved\":true}"),"unknown-or-invalid-field");
        Reject("nested approval key forbidden",Block(Json("pdf.read","{\"UserApproved\":\"true\"}")),"unsupported-arg");
        Reject("case-sensitive property schema",Block("{\"Skill\":\"pdf.read\",\"description\":\"x\",\"args\":{}}"),"unknown-or-invalid-field");
        Reject("unknown skill",Block(Json("shell.execute")),"unknown-skill");
        Reject("case-sensitive ID",Block(Json("PDF.READ")),"unknown-skill");
        Reject("future external vision ID",Block(Json("vision.analyze")),"unknown-skill");
        Check(SkillProposalParser.Parse(Message(valid),3,Array.Empty<SkillInfo>()).ReasonCode=="skill-not-registered","registered ID required");
        Check(SkillProposalParser.Parse(Message(valid),3,[Registry[0],Registry[0]]).ReasonCode=="ambiguous-registration","duplicate registry ID rejected");
        Check(SkillProposalParser.Parse(Message(valid),3,[Registry[0] with {Risk=SkillRisk.ExternalService}]).ReasonCode=="skill-risk-mismatch","registry risk mismatch rejected");
        var unavailable=SkillProposalParser.Parse(Message(valid),3,[Registry[0] with {Available=false,Requirement="trusted prerequisite"}]);
        Check(unavailable.Status==SkillProposalStatus.Unavailable && unavailable.Proposal is {Available:false,UserApproved:false,Requirement:"trusted prerequisite"},"registry unavailable model cannot approve");

        foreach(var path in new[]{"../private.txt","/etc/passwd","C:\\\\Windows\\\\System32","file:///secret.txt"})
            Reject("model-specified host path rejected",Block(Json("pdf.read","{\"path\":\""+path+"\"}")),"unsupported-arg");
        Reject("model-specified image path rejected",Block(Json("image.inspect","{\"path\":\"/secret.png\"}")),"unsupported-arg");
        Reject("model-specified output path rejected",Block(Json("pdf.create","{\"outputPath\":\"../new.pdf\"}")),"unsupported-arg");
        Reject("model-specified endpoint rejected",Block(Json("mcp.tools.list","{\"endpoint\":\"http://127.0.0.1:8000/mcp\"}")),"unsupported-arg");
        Reject("model-specified MCP protocol rejected",Block(Json("mcp.tools.list","{\"protocol\":\"2025-11-25\"}")),"unsupported-arg");
        Reject("model-specified credentials rejected",Block(Json("web.read","{\"apiKey\":\"secret\"}")),"unsupported-arg");
        Reject("model-specified shell command rejected",Block(Json("image.create","{\"command\":\"run\"}")),"unsupported-arg");
        Reject("unicode bidi control in description",Block("{\"skill\":\"pdf.read\",\"description\":\"a\\u202eb\",\"args\":{}}"));
        Reject("zero-width format character in title",Block(Json("pdf.create","{\"title\":\"x\\u200by\"}")),"invalid-title");
        Reject("control character in local text",Block(Json("pdf.create","{\"text\":\"abc\\u0000\"}")),"invalid-document-text");
        Reject("page 0",Block(Json("pdf.read","{\"startPage\":\"0\"}")),"invalid-page");
        Reject("page exceeds max",Block(Json("pdf.read","{\"startPage\":\"100001\"}")),"invalid-page");
        Reject("negative page",Block(Json("pdf.read","{\"startPage\":\"-1\"}")),"invalid-page");
        Reject("reversed page range",Block(Json("pdf.read","{\"startPage\":\"3\",\"endPage\":\"2\"}")),"invalid-page-range");
        Reject("too many specified pages",Block(Json("pdf.read","{\"startPage\":\"2\",\"endPage\":\"32\"}")),"invalid-page-range");
        Check(Parse(Block(Json("pdf.read","{\"startPage\":\"0002\"}"))).Proposal!.Prefill["startPage"]=="2","page values canonicalized");

        var pdf=Parse(Block(Json("pdf.create","{\"title\":\"한글 title\",\"text\":\"line1\\nline2\"}"))).Proposal!;
        Check(pdf.Prefill["text"]=="line1\nline2" && pdf.RequiredUserFields.IsEmpty && !pdf.UserApproved,"local document text preserved; no approval");
        Check(Parse(Block(Json("pdf.create"))).Proposal!.RequiredUserFields.SequenceEqual(["title","text"]),"missing local fields user-supplied");
        Check(Parse(Block(Json("image.inspect"))).Proposal!.RequiredUserFields.SequenceEqual(["path"]),"image input picker required");
        Check(Parse(Block(Json("mcp.tools.list"))).Proposal!.RequiredUserFields.SequenceEqual(["endpoint"]),"MCP endpoint manual only");
        var graphic=Parse(Block(Json("image.create","{\"title\":\"Example\",\"format\":\"png\",\"width\":\"800\",\"height\":\"450\",\"background\":\"#abcdEF\",\"accent\":\"#123456\"}"))).Proposal!;
        Check(graphic.Prefill.Count==6 && graphic.Prefill["background"]=="#ABCDEF" && !graphic.UserApproved,"graphic safe values only");
        Reject("unsupported image format",Block(Json("image.create","{\"format\":\"jpg\"}")),"invalid-image-format");
        Reject("oversized image width",Block(Json("image.create","{\"width\":\"2049\"}")),"invalid-image-size");
        Reject("undersized image height",Block(Json("image.create","{\"height\":\"1\"}")),"invalid-image-size");
        Reject("bad image color",Block(Json("image.create","{\"accent\":\"#zzzzzz\"}")),"invalid-image-color");
        var web=Parse(Block(Json("web.read","{\"url\":\"https://example.org/docs\"}"))).Proposal!;
        Check(web.Prefill.Count==0 && web.DisplayOnly["url"]=="https://example.org/docs" && web.RequiredUserFields.SequenceEqual(["url"]) && !web.UserApproved,"public URL display-only and manual field required");
        Check(Parse(Block(Json("web.read"))).Proposal!.RequiredUserFields.SequenceEqual(["url"]),"missing URL manual entry");
        foreach(var url in new[]{"file:///etc/passwd","https://127.0.0.1/","http://10.0.0.1/","http://localhost/","http://localhost.localdomain/","http://test.local/","https://user:pw@example.org/","https://example.org/?token=secret","https://example.org/#frag","https://example.org:444/","https://internal.internal/","https://xn--xample-9ua.org/","https://example.org/a b"})
        {
            // localhost.localdomain is a local-name shape, not a valid public suggestion either.
            var q=Parse(Block(Json("web.read","{\"url\":\""+url+"\"}")));
            Check(q.Status==SkillProposalStatus.Rejected,"reject invalid destination "+url+" ("+q.ReasonCode+")");
        }
        Check(SkillProposalParser.PublicModelPrompt.Contains(Tick+"nflux-skill",StringComparison.Ordinal)
            && SkillProposalParser.PublicModelPrompt.Contains("never claim it was executed",StringComparison.Ordinal)
            && SkillProposalParser.PublicModelPrompt.Contains("never permission",StringComparison.Ordinal),"provider prompt specifies proposal only");
        Console.WriteLine($"ALL {passed} SKILL PROPOSAL PARSER CHECKS PASSED; no skill implementation invoked.");
        return 0;
    }
}
