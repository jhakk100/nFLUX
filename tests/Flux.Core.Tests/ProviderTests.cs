using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flux.Core;
using Flux.Core.Providers;

public static class ProviderTests
{
    public static async Task RunAsync()
    {
        var history = new[] { new MessageInfo(Guid.NewGuid(), "user", "이전 대화", DateTimeOffset.UtcNow) };
        var request = new PlanRequest("샘플 요청", history);
        var task = new PlannedTask("검토", "독립 작업");
        using var handler = new FakeHandler(
            Completion("{\"tasks\":[{\"title\":\"검토\",\"instruction\":\"독립 작업\"}]}"),
            Completion("작업 결과"),
            Completion("통합 결과"));
        using (var provider = new OpenAiCompatibleProvider("http://localhost:1234/v1", "coordinator-test", "worker-test", handler))
        {
            Assert(handler.CallCount == 0, "Provider construction made a request.");
            var plan = await provider.PlanAsync(request, CancellationToken.None);
            Assert(plan.Count == 1 && plan[0] == task, "Valid planner JSON was not parsed.");
            Assert(await provider.ExecuteAsync(new WorkerRequest(request.Prompt, task, history), default) == "작업 결과", "Worker result incorrect.");
            Assert(await provider.SynthesizeAsync(new SynthesisRequest(request.Prompt, new[]
            {
                new WorkItemInfo(Guid.NewGuid(), task.Title, task.Instruction, WorkStatus.Completed, "작업 결과", null)
            }, history), default) == "통합 결과", "Synthesis result incorrect.");
            Assert(handler.Models.SequenceEqual(new[] { "coordinator-test", "worker-test", "coordinator-test" }), "Main/worker routing is incorrect.");
            Assert(handler.Paths.All(path => path == "http://127.0.0.1:1234/v1/chat/completions"), "Endpoint normalized incorrectly.");
            Assert(handler.Payloads[0].Contains("샘플 요청") && handler.Payloads[0].Contains("이전 대화"), "Prompt/history omitted.");
            Assert(handler.Payloads[2].Contains("작업 결과"), "Worker output missing from synthesis evidence.");
        }

        // Fenced valid plan and duplicate/oversized/malformed plans.
        var invalidResponses = new[]
        {
            "not JSON",
            "{\"tasks\":[]}",
            "{\"tasks\":[{\"title\":\"검토\",\"instruction\":\"a\"},{\"title\":\"검토\",\"instruction\":\"b\"}]}",
            "{\"tasks\":[{\"title\": 2,\"instruction\":\"a\"}]}",
            "{\"tasks\":[{\"title\":\"검토\",\"instruction\":\"\"}]}"
        };
        using (var fenced = new OpenAiCompatibleProvider("http://127.0.0.1:11434", "a", "b",
            new FakeHandler(Completion("```json\n{\"tasks\":[{\"title\":\"검토\",\"instruction\":\"독립 작업\"}]}\n```"))))
            Assert((await fenced.PlanAsync(request, default)).Count == 1, "Fenced JSON rejected.");
        foreach (var invalid in invalidResponses)
        {
            using var bad = new OpenAiCompatibleProvider("http://127.0.0.1:1234/v1", "a", "b", new FakeHandler(Completion(invalid)));
            await ExpectThrowsAsync<ModelProviderException>(() => bad.PlanAsync(request, default));
        }
        using (var oversized = new OpenAiCompatibleProvider("http://127.0.0.1:1234/v1", "a", "b",
            new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('a', 600_000)) })))
            await ExpectThrowsAsync<ModelProviderException>(() => oversized.PlanAsync(request, default));

        using (var badHttp = new OpenAiCompatibleProvider("http://127.0.0.1:1234/v1", "a", "b", new FakeHandler(
            new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("secret-value-should-not-appear") })))
        {
            var ex = await ExpectThrowsAsync<ModelProviderException>(() => badHttp.PlanAsync(request, default));
            Assert(ex.Message.Contains("401") && !ex.Message.Contains("secret-value-should-not-appear"), "Raw server error escaped.");
        }

        var canceledHandler = new FakeHandler(Completion("unused"));
        using (var provider = new OpenAiCompatibleProvider("http://127.0.0.1:1234/v1", "a", "b", canceledHandler))
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await ExpectThrowsAsync<OperationCanceledException>(() => provider.PlanAsync(request, cts.Token));
            Assert(canceledHandler.CallCount == 0, "Canceled request was sent.");
        }
        using (var inFlight = new OpenAiCompatibleProvider("http://127.0.0.1:1234/v1", "a", "b", new DelayingHandler()))
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
            await ExpectThrowsAsync<OperationCanceledException>(() => inFlight.PlanAsync(request, cts.Token));

        using (var timedOut = new OpenAiCompatibleProvider("http://127.0.0.1:1234/v1", "a", "b",
            new DelayingHandler(), timeout: TimeSpan.FromMilliseconds(50)))
            await ExpectThrowsAsync<ModelProviderException>(() => timedOut.PlanAsync(request, default));

        foreach (var url in new[] { "https://api.openai.com/v1", "http://192.168.50.10:1234/v1", "http://localhost:1234/v1?x=a", "http://user:pass@localhost:1234/v1" })
            AssertThrows<ArgumentException>(() => new OpenAiCompatibleProvider(url, "a", "b"));
        AssertThrows<ArgumentException>(() => new OpenAiCompatibleProvider("http://127.0.0.1:1234/v1", "a:cloud", "b"));

        using var modelListHandler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":[{\"id\":\"coordinator-test\"},{\"id\":\"worker-test\"},{\"id\":\"worker-test\"},{\"id\":\"unwanted:cloud\"}]}")
        });
        var models = await OpenAiCompatibleProvider.ListModelsAsync("http://localhost:1234/v1", null, default, modelListHandler);
        Assert(models.SequenceEqual(new[] {"coordinator-test", "worker-test"}) &&
               modelListHandler.Paths.Single() == "http://127.0.0.1:1234/v1/models", "Model list invalid.");

        var demo = new DemoModelProvider();
        Assert(demo.Name.Contains("데모"), "Demo provider not clearly identified.");
        var demoPlan = await demo.PlanAsync(request, default);
        var demoResult = await demo.ExecuteAsync(new WorkerRequest(request.Prompt, demoPlan[0], history), default);
        Assert(demoResult.Contains("실제 AI 추론 없음"), "Demo result not labeled.");
        Console.WriteLine("PASS: provider routing, planning JSON, model listing, request cancellation/timeouts, local endpoint guard, bounded response, HTTP errors, offline demo");
    }

    private static HttpResponseMessage Completion(string text)
    {
        string payload = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = text }, finish_reason = "stop" } }
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
    }

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void AssertThrows<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task<T> ExpectThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T ex) { return ex; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class FakeHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public int CallCount => Paths.Count;
        public List<string> Paths { get; } = new();
        public List<string> Models { get; } = new();
        public List<string> Payloads { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Paths.Add(request.RequestUri!.AbsoluteUri);
            if (request.Content != null)
            {
                var payload = await request.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(payload);
                Models.Add(doc.RootElement.GetProperty("model").GetString()!);
                // Unescape the outer JSON before checking that the Korean prompt appears.
                Payloads.Add(doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            }
            return _responses.Dequeue();
        }
    }

    private sealed class DelayingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return Completion("unexpected");
        }
    }
}
