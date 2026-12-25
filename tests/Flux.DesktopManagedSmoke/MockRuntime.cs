using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Flux.Core.Connections;
using Flux.Core.Rooms;

sealed class MockRuntime : IEngineRuntime
{
    public const string Tag = "fixture:1b";
    public bool Windows => true;
    public bool Mac => false;
    public int ChoosePort() => 41235;
    public int Starts, Kills, Requests, Posts;
    public bool Crashed, Resident = true;
    public readonly TaskCompletionSource Probing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IEngineProcess Start(ProcessStartInfo start, bool captureCatalog)
    {
        Starts++;
        return start.ArgumentList[0] switch
        {
            "list" or "check" => new Child(this, true),
            "serve" => new Child(this, false),
            _ => throw new InvalidDataException()
        };
    }

    sealed class Child(MockRuntime owner, bool completed) : IEngineProcess
    {
        private bool killed;
        public bool HasExited => completed || killed || owner.Crashed;
        public bool OwnsListener(int port) => !HasExited && port == owner.ChoosePort();
        public Task<byte[]> ReadCatalogAsync(CancellationToken ct) =>
            Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new[] { new { tag = Tag, installed = true } }));
        public Task<int> WaitAsync(CancellationToken ct) => Task.FromResult(0);
        public void Kill() { killed = true; owner.Kills++; }
        public void Dispose() { }
    }

    public HttpMessageHandler Transport() => new Handler(this);

    sealed class Handler(MockRuntime owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            owner.Requests++;
            var uri = request.RequestUri!;
            if (uri.Host != "127.0.0.1" || uri.Port != owner.ChoosePort()) throw new InvalidDataException();
            if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/ps")
            {
                owner.Probing.TrySetResult();
                await owner.Ready.Task.WaitAsync(ct);
                var name = owner.Resident ? Tag : "different:1b";
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { models = new[] { new { name } } }) };
            }
            if (request.Method != HttpMethod.Post || uri.AbsolutePath != "/v1/chat/completions")
                throw new InvalidDataException();
            owner.Posts++;
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { finish_reason = "stop", message = new { content = "OK" } } } })
            };
        }
    }
}

sealed class UnexpectedRoute : HttpMessageHandler, IChatRoomProvider
{
    public string Name => "blocked";
    public int Calls;
    public Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        throw new InvalidDataException("Unexpected legacy route");
    }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        throw new InvalidDataException("Unexpected API route");
    }
}
