using System.Reflection;
using Avalonia;
using Flux.Desktop;

const string prefix = "Avalonia.Native was not able to start the RenderTimer. Native error code is: ";
var helper = typeof(App).Assembly.GetType("Flux.Desktop.NativeRenderTimerDiagnostic", true)!;
var flags = BindingFlags.NonPublic | BindingFlags.Static;
var parse = helper.GetMethod("TryParseCode", flags)!;
var find = helper.GetMethod("Find", flags)!;
var origin = helper.GetMethod("IsOrigin", flags)!;
var native = typeof(AvaloniaNativePlatformOptions).Assembly.GetType("Avalonia.Native.AvaloniaNativeRenderTimer",true)!;
var add = native.GetEvent("Tick",BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)!.GetAddMethod(true);
static void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}
bool Parse(string? message, int? wanted)
{
    object?[] args = [message, -1];
    bool accepted = (bool)parse.Invoke(null,args)!;
    return accepted == wanted.HasValue && (int)args[1]! == (wanted ?? 0);
}
Check(Parse(prefix+"-6661",-6661) && Parse(prefix+"1",1) &&
      Parse(prefix+"-2147483648",int.MinValue) && Parse(prefix+"2147483647",int.MaxValue),
    "exact native signed int32 codes");
foreach (var bad in new string?[] { null, "", "unrelated -6661", prefix+"", prefix+"0", prefix+"-0",
    prefix+"+1", prefix+"001", prefix+"-06661", prefix+"-2147483649", prefix+"2147483648",
    prefix+"\n-6661", prefix+"-6661\ncredential", prefix+"-6661 /private/path", prefix+"-6661 ",
    prefix+"-６６６１", prefix+"−6661", prefix+"0x80004005", prefix+new string('8',500) })
    Check(Parse(bad,null), "reject invalid or untrusted message form");
Check((bool)origin.Invoke(null,[add])!, "exact library add_Tick identity recognized (metadata only)");
Check(!(bool)origin.Invoke(null,[native.GetEvent("Tick")!.GetRemoveMethod(true)])!, "wrong native method rejected");
Check(!(bool)origin.Invoke(null,[typeof(Avalonia.Native.AvaloniaNativeRenderTimer).GetMethod("add_Tick")])!,
    "same-name method from different assembly rejected");
Exception forged;
try { Avalonia.Native.AvaloniaNativeRenderTimer.add_Tick(); throw new Exception(); }
catch (InvalidOperationException ex) { forged=ex; }
Check(find.Invoke(null,[forged])==null && find.Invoke(null,[new Exception("wrapper",forged)])==null &&
    find.Invoke(null,[new InvalidOperationException(prefix+"-6661")])==null,
    "forged message or wrapped impostor cannot produce code");
var report = Activator.CreateInstance(helper,[-6661])!;
var guidance = helper.GetMethod("Guidance",BindingFlags.NonPublic|BindingFlags.Instance)!;
var ko=(string)guidance.Invoke(report,[false])!;
var en=(string)guidance.Invoke(report,[true])!;
Check(ko.Contains("-6661") && ko.Contains("원인은 미확인") && en.Contains("-6661") &&
    en.Contains("not a confirmed cause") && !en.Contains("credential"),"bounded bilingual guidance");
Console.WriteLine("Native startup diagnostic parser/provenance tests passed; no native library operation, display or user process invoked.");

namespace Avalonia.Native
{
    // Same full type and method name, but this assembly is not Avalonia.Native.
    public static class AvaloniaNativeRenderTimer
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static void add_Tick() =>
            throw new InvalidOperationException("Avalonia.Native was not able to start the RenderTimer. Native error code is: -6661");
    }
}
