using Flux.Core.Connections;
using Flux.Core.Skills;
using System.Diagnostics;
// Explicit local-only test; no personal files, credentials or external endpoint.
var modelId = args.Length > 0 ? args[0] : "nflux-gemma-e4b-vision-test";
var tmp=Directory.CreateTempSubdirectory("nflux-vision-check-");
try {
 var path=Path.Combine(tmp.FullName,"synthetic.png");
 var config=Path.Combine(tmp.FullName,"connections.json");
 File.WriteAllBytes(path,Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAJklEQVR4nO3NsQkAAAjAsP7/tF7hIASyp5pjAoFAIBAIBAKB4EmwOkv8Lm7+zY4AAAAASUVORK5CYII="));
 using var registry=new ApiConnectionRegistry(config);
 var conn=registry.Register("local synthetic vision","http://127.0.0.1:12345/v1",false,false);
 var skill=new ImageDescribeAiSkill(registry);
 var args2=new Dictionary<string,string>{{"path",path},{"connectionId",conn.Id.ToString()},{"modelId",modelId},{"prompt","What color is the entire image? Answer only the color in English."}};
 using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(60));
 var denied=await skill.ExecuteAsync(new(skill.Info.Id,args2,false),ct.Token);
 if(denied.Success) throw new Exception("Unapproved description unexpectedly succeeded");
 Console.WriteLine("PASS explicit approval guard");
 var sw=Stopwatch.StartNew();
 var r=await skill.ExecuteAsync(new(skill.Info.Id,args2,true),ct.Token);
 Console.WriteLine(r.Message);
 var answer=r.Message.Split("\n\n").Last().Trim().TrimEnd('.');
 if(!r.Success||!answer.Equals("Blue",StringComparison.OrdinalIgnoreCase)) throw new Exception("Semantic result not confirmed");
 Console.WriteLine($"PASS real ImageDescribeAiSkill registered local provider: {sw.Elapsed.TotalSeconds:F2}s");
} finally { foreach(var file in tmp.EnumerateFiles()) file.Delete(); tmp.Delete(); }
