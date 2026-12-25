using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Flux.Core;

/// <summary>
/// One durable conversation, one coordinator. Only the coordinator commits an
/// assistant answer. Every run is identified by a lease and a revision; late
/// responses from superseded work are discarded even if a backend ignores cancellation.
/// </summary>
public sealed partial class FluxService
{
    public const int MaxPromptLength = 32_768;
    public const int MaxTasks = 4;
    internal const int MaxResultLength = 65_536;
    private const int MaxHistoryCharacters = 64_000;
    private const string DefaultSessionTitle = "새 대화";

    private readonly object _gate = new();
    private readonly FluxStore _store;
    // One active model request at a time across all sessions by default.
    // Distinct worker contexts do not imply loading separate model weights.
    private readonly SemaphoreSlim _modelGate = new(1, 1);
    // A detached request can still be running on the same provider. Do not reuse
    // that instance until it drains; a replacement provider remains responsive.
    private readonly ConditionalWeakTable<IModelProvider, SemaphoreSlim> _providers = new();
    private readonly Dictionary<Guid, RunLease> _active = new();
    private FluxSnapshot _state;

    private sealed record RunLease(Guid SessionId, Guid JobId, int Revision,
        CancellationTokenSource Cancellation, SemaphoreSlim ProviderGate);

    public event Action? Changed;

    private static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FLUX2", "state.json");

    /// <summary>Offline only. Returns the preserved damaged file path, or null if it was missing.</summary>
    public static string? RestoreBackup(string? storagePath = null) => FluxStore.RestoreBackup(storagePath ?? DefaultPath);

    public FluxService(string? storagePath = null)
    {
        _store = new FluxStore(storagePath ?? DefaultPath);
        var loaded = _store.Load();
        if (loaded is null)
        {
            var project = new ProjectInfo(Guid.NewGuid(), "개인 작업") { IsPersonal=true };
            _state = new FluxSnapshot([project],
                [new SessionInfo(Guid.NewGuid(), project.Id, DefaultSessionTitle, [], null) { SamplingSeed = SamplingSeedGenerator.NewDistinct([]) }]);
            _store.Save(_state);
        }
        else
        {
            _state = loaded;
            var recovered = loaded.Sessions.Select(session =>
                session.Job is { } job && IsActive(job.Status)
                    ? session with { Job = StopJob(job, JobStatus.Interrupted,
                        "앱이 종료되어 작업이 중단되었습니다. 다시 시작할 수 있습니다.") }
                    : session).ToArray();
            if (recovered.Where((s, i) => s != loaded.Sessions[i]).Any())
                CommitLocked(loaded with { Sessions = recovered });
        }
    }

    public FluxSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new FluxSnapshot(
                _state.Projects.ToArray(),
                _state.Sessions.Select(s => s with
                {
                    Messages = s.Messages.ToArray(),
                    Job = Clone(s.Job),
                    JobHistory = s.JobHistory.Select(j => Clone(j)!).ToArray()
                }).ToArray()) { HandoffDeviceId = _state.HandoffDeviceId };
        }
    }

    public (Guid SessionId, Guid ProjectId)[] SessionScopes()
    {
        lock (_gate) return _state.Sessions.Select(s => (s.Id, s.ProjectId)).ToArray();
    }

    /// <summary>Metadata-only authoritative project child membership. No prompt/history/model access.</summary>
    public void EnsureProjectRoleTags(Guid projectId)
    {
        bool changed=false;
        lock(_gate)
        {
            var project=_state.Projects.SingleOrDefault(p=>p.Id==projectId)??throw new ArgumentException("Project not found.");
            if(project.IsPersonal)return;
            var used=_state.Sessions.Where(s=>s.ProjectId==projectId&&s.RoleTag!=null).Select(s=>s.RoleTag!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int index=1;
            var sessions=_state.Sessions.Select(s=>
            {
                if(s.ProjectId!=projectId||s.RoleTag!=null)return s;
                string tag;
                do {tag="S-"+(index++).ToString(System.Globalization.CultureInfo.InvariantCulture);}while(!used.Add(tag));
                changed=true;
                return s with{RoleTag=tag};
            }).ToArray();
            if(changed)CommitLocked(_state with {Sessions=sessions});
        }
        if(changed)Notify();
    }

    public ProjectChildRoster ProjectRoster(Guid projectId)
    {
        lock (_gate)
        {
            var project = _state.Projects.SingleOrDefault(p=>p.Id==projectId)
                ?? throw new ArgumentException("프로젝트가 없습니다.");
            return new(project.Id,project.IsPersonal,project.IsPersonal ? [] : _state.Sessions.Where(s=>s.ProjectId==projectId)
                .Select(s=>new ProjectChild(s.Id,s.RoleTag,s.Title,s.SamplingSeed,s.IsShared)).ToArray());
        }
    }

    public Guid CreateProject(string name) => CreateProject(name, null);

    public Guid CreateProject(string name, string? userSelectedExistingFolder)
    {
        name = Normalize(name, 100, nameof(name));
        var folder = ProjectFolder.Validate(userSelectedExistingFolder);
        var id = Guid.NewGuid();
        lock (_gate)
        {
            CommitLocked(_state with { Projects = [.. _state.Projects, new ProjectInfo(id, name) { WorkspaceFolder = folder }] });
        }
        Notify();
        return id;
    }

    /// <summary>Assign an existing user-selected folder; null clears the association.</summary>
    public void SetProjectFolder(Guid projectId, string? userSelectedExistingFolder)
    {
        var folder = ProjectFolder.Validate(userSelectedExistingFolder);
        lock (_gate)
        {
            var project = _state.Projects.SingleOrDefault(p => p.Id == projectId)
                ?? throw new ArgumentException("프로젝트가 없습니다.", nameof(projectId));
            if (project.WorkspaceFolder == folder) return;
            CommitLocked(_state with { Projects = _state.Projects.Select(p => p.Id == projectId
                ? p with { WorkspaceFolder = folder } : p).ToArray() });
        }
        Notify();
    }

    /// <summary>Revalidate the saved folder before suggesting it in a local chooser.</summary>
    public string? GetValidProjectFolder(Guid projectId)
    {
        lock (_gate)
        {
            var project = _state.Projects.SingleOrDefault(p => p.Id == projectId)
                ?? throw new ArgumentException("프로젝트가 없습니다.", nameof(projectId));
            try { return ProjectFolder.Validate(project.WorkspaceFolder); }
            catch (ArgumentException) { return null; } // preserve the persisted display path
        }
    }

    public Guid CreateSession(Guid projectId, string title = DefaultSessionTitle)
        => CreateSession(projectId, title, null);

    public string SuggestRoleTag(Guid projectId)
    {
        lock (_gate)
        {
            if (!_state.Projects.Any(p => p.Id == projectId)) throw new ArgumentException("프로젝트가 없습니다.");
            var used = _state.Sessions.Where(s => s.ProjectId == projectId).Select(s => s.RoleTag)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i <= used.Count + 1; i++)
            {
                var tag = "S-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!used.Contains(tag)) return tag;
            }
            throw new InvalidOperationException();
        }
    }

    private void CheckRoleTagLocked(Guid projectId, Guid sessionId, string? roleTag)
    {
        if (roleTag != null && _state.Sessions.Any(s => s.ProjectId == projectId && s.Id != sessionId &&
            string.Equals(s.RoleTag, roleTag, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("같은 프로젝트에 이미 있는 이름표입니다.");
    }

    public Guid CreateSession(Guid projectId, string title, string? roleTag)
    {
        title = Normalize(title, 160, nameof(title));
        roleTag = SessionRoleTag.Normalize(roleTag);
        var id = Guid.NewGuid();
        lock (_gate)
        {
            if (!_state.Projects.Any(p => p.Id == projectId))
                throw new ArgumentException("프로젝트가 없습니다.", nameof(projectId));
            if (roleTag==null && !_state.Projects.Single(p=>p.Id==projectId).IsPersonal)
                roleTag=SuggestRoleTag(projectId);
            CheckRoleTagLocked(projectId, id, roleTag);
            CommitLocked(_state with
            {
                Sessions = [.. _state.Sessions, new SessionInfo(id, projectId, title, [], null) { RoleTag = roleTag, SamplingSeed = SamplingSeedGenerator.NewDistinct(_state.Sessions.Where(s=>s.ProjectId==projectId).Select(s=>s.SamplingSeed)) }]
            });
        }
        Notify();
        return id;
    }

    public int EnsureSamplingSeed(Guid sessionId)
    {
        int seed;
        lock (_gate)
        {
            var session = FindSessionLocked(sessionId);
            if (session.SamplingSeed is int existing) return existing;
            seed = SamplingSeedGenerator.NewDistinct(_state.Sessions.Where(s=>s.ProjectId==session.ProjectId).Select(s=>s.SamplingSeed));
            ReplaceSessionLocked(session with { SamplingSeed = seed });
        }
        Notify();
        return seed;
    }

    public void RenameSession(Guid sessionId, string title)
    {
        title = Normalize(title, 160, nameof(title));
        lock (_gate)
        {
            var session = FindSessionLocked(sessionId);
            ReplaceSessionLocked(session with { Title = title });
        }
        Notify();
    }

    public void RenameSession(Guid sessionId, string title, string? roleTag)
    {
        title = Normalize(title, 160, nameof(title));
        roleTag = SessionRoleTag.Normalize(roleTag);
        lock (_gate)
        {
            var session = FindSessionLocked(sessionId);
            if(roleTag==null && !_state.Projects.Single(p=>p.Id==session.ProjectId).IsPersonal)
                roleTag=session.RoleTag ?? SuggestRoleTag(session.ProjectId);
            CheckRoleTagLocked(session.ProjectId, sessionId, roleTag);
            ReplaceSessionLocked(session with { Title = title, RoleTag = roleTag });
        }
        Notify();
    }

    public Task StartAsync(Guid sessionId, string prompt, IModelProvider provider,
        CancellationToken ct = default)
        => Launch(sessionId, prompt, provider, revise: false, ct);

    public Task ReviseAsync(Guid sessionId, string prompt, IModelProvider provider,
        CancellationToken ct = default)
        => Launch(sessionId, prompt, provider, revise: true, ct);

    public Task ReviseAsync(Guid sessionId, Guid expectedJobId, int expectedRevision, string prompt,
        IModelProvider provider, CancellationToken ct = default)
        => Launch(sessionId, prompt, provider, true, ct, expectedJobId, expectedRevision);

    /// <summary>Retry the saved prompt. Only the same interrupted provider may continue a committed plan.</summary>
    public Task ResumeAsync(Guid sessionId, Guid expectedJobId, int expectedRevision, IModelProvider provider,
        CancellationToken ct = default)
        => Launch(sessionId, "", provider, false, ct, expectedJobId, expectedRevision, resume: true);

    private static void CheckJob(JobInfo? job, Guid? expectedJobId, int? expectedRevision)
    {
        if (expectedJobId.HasValue && (job is null || job.Id != expectedJobId || job.Revision != expectedRevision))
            throw new InvalidOperationException("작업 또는 리비전이 변경되었습니다. 최신 상태를 확인하세요.");
    }

    private Task Launch(Guid sessionId, string prompt, IModelProvider provider,
        bool revise, CancellationToken ct, Guid? expectedJobId = null, int? expectedRevision = null, bool resume = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!resume) prompt = Normalize(prompt, MaxPromptLength, nameof(prompt));
        WorkItemInfo[] checkpoint = [];
        var providerName = Normalize(provider.Name, 256, nameof(provider));
        ct.ThrowIfCancellationRequested();
        RunLease? superseded = null;
        RunLease lease;
        MessageInfo[] history;
        lock (_gate)
        {
            var session = FindSessionLocked(sessionId);
            var previous = session.Job;
            CheckJob(previous, expectedJobId, expectedRevision);
            ct.ThrowIfCancellationRequested();
            if (resume)
            {
                if (previous is null || previous.Status is not (JobStatus.Interrupted or JobStatus.Failed or JobStatus.Cancelled))
                    throw new InvalidOperationException("중단되었거나 실패한 작업만 재개할 수 있습니다.");
                prompt = previous.Prompt;
                if (previous.Status == JobStatus.Interrupted && previous.Provider == providerName)
                    checkpoint = previous.Tasks.Select(t => t.Status == WorkStatus.Completed ? t :
                        t with { Status = WorkStatus.Pending, Result = null, Error = null }).ToArray();
            }
            if (revise && (previous is null || !IsActive(previous.Status)))
                throw new InvalidOperationException("진행 중인 작업만 수정할 수 있습니다. 새 작업으로 시작하세요.");
            if (!revise && previous is not null && IsActive(previous.Status))
                throw new InvalidOperationException("작업이 진행 중입니다. 변경하려면 수정 또는 취소하세요.");

            var archived = session.JobHistory;
            if (previous is not null)
            {
                var oldJob = revise
                    ? StopJob(previous, JobStatus.Cancelled, $"요구사항 수정: r{previous.Revision + 1}로 대체됨.")
                    : previous;
                archived = [.. archived, oldJob];
            }

            var job = new JobInfo(revise || resume ? previous!.Id : Guid.NewGuid(),
                revise || resume ? checked(previous!.Revision + 1) : 1, prompt, providerName,
                checkpoint.Length == 0 ? JobStatus.Planning : JobStatus.Running, checkpoint, null);

            lease = new RunLease(sessionId, job.Id, job.Revision,
                CancellationTokenSource.CreateLinkedTokenSource(ct),
                _providers.GetValue(provider, static _ => new SemaphoreSlim(1, 1)));
            history = BoundHistory(session.Messages);
            var title = session.Title == DefaultSessionTitle && session.Messages.Length == 0
                ? TitleFromPrompt(prompt)
                : session.Title;

            try
            {
                // Save new revision and user message before invalidating the old
                // lease. If save fails, existing work remains valid.
                ReplaceSessionLocked(session with
                {
                    Title = title,
                    Messages = resume ? session.Messages : [.. session.Messages, NewMessage("user", prompt)],
                    Job = job,
                    JobHistory = archived
                });
            }
            catch
            {
                lease.Cancellation.Dispose();
                throw;
            }

            _active.TryGetValue(sessionId, out superseded);
            _active[sessionId] = lease;
        }

        // Cancellation callbacks can execute synchronously, so do not call
        // them while holding the state lock.
        SafeCancel(superseded);
        Notify();
        return Task.Run(() => RunPipelineAsync(lease, prompt, provider, history, checkpoint));
    }

    public void Cancel(Guid sessionId) => CancelCore(sessionId, null, null);
    public void Cancel(Guid sessionId, Guid expectedJobId, int expectedRevision)
        => CancelCore(sessionId, expectedJobId, expectedRevision);

    private void CancelCore(Guid sessionId, Guid? expectedJobId, int? expectedRevision)
    {
        RunLease? lease = null;
        bool changed = false;
        try
        {
            lock (_gate)
            {
                var session = FindSessionLocked(sessionId);
                CheckJob(session.Job, expectedJobId, expectedRevision);
                if (session.Job is not { } job || !IsActive(job.Status)) return;
                _active.Remove(sessionId, out lease);
                changed = true;
                CommitStopLocked(session, job, JobStatus.Cancelled, "사용자가 작업을 취소했습니다.");
            }
        }
        finally
        {
            SafeCancel(lease);
            if (changed) Notify();
        }
    }

    private void CommitStopLocked(SessionInfo session, JobInfo job, JobStatus status, string error)
    {
        try { ReplaceSessionLocked(session with { Job = StopJob(job, status, error) }); }
        catch
        {
            // A failed disk write must not leave an active job without a run lease.
            var stopped = session with { Job = StopJob(job, status, "작업 상태를 저장하지 못했습니다.") };
            _state = _state with { Sessions = _state.Sessions.Select(s => s.Id == stopped.Id ? stopped : s).ToArray() };
            throw;
        }
    }

    private async Task RunPipelineAsync(RunLease lease, string prompt,
        IModelProvider provider, MessageInfo[] history, WorkItemInfo[] checkpoint)
    {
        var ct = lease.Cancellation.Token;
        Guid? currentWorkId = null;
        try
        {
            var tasks = checkpoint;
            if (tasks.Length == 0)
            {
                var plan = await CallModelAsync(lease, ct,
                    () => provider.PlanAsync(new PlanRequest(prompt, history.ToArray()), ct))
                    .ConfigureAwait(false);
                tasks = ValidatePlan(plan);
                if (!TryUpdate(lease, job => job with { Status = JobStatus.Running, Tasks = tasks }))
                    return;
            }

            // Workers are independent and bounded. Each starts with the same
            // conversation history but receives only its own task.
            foreach (var task in tasks)
            {
                ct.ThrowIfCancellationRequested();
                if (task.Status == WorkStatus.Completed) continue;
                currentWorkId = task.Id;
                if (!TryUpdate(lease, job => UpdateWork(job, task.Id,
                        work => work with { Status = WorkStatus.Running })))
                    return;
                var result = await CallModelAsync(lease, ct,
                    () => provider.ExecuteAsync(
                        new WorkerRequest(prompt, new PlannedTask(task.Title, task.Instruction), history.ToArray()), ct))
                    .ConfigureAwait(false);
                result = ValidateResult(result, "작업자");
                if (!TryUpdate(lease, job => UpdateWork(job, task.Id,
                        work => work with { Status = WorkStatus.Completed, Result = result })))
                    return;
                currentWorkId = null;
            }

            JobInfo? synthesisJob = null;
            if (!TryUpdate(lease, job =>
                {
                    synthesisJob = job with { Status = JobStatus.Synthesizing };
                    return synthesisJob;
                }))
                return;

            var answer = await CallModelAsync(lease, ct,
                () => provider.SynthesizeAsync(new SynthesisRequest(prompt,
                    synthesisJob!.Tasks.ToArray(), history.ToArray()), ct))
                .ConfigureAwait(false);
            answer = ValidateResult(answer, "조정자");
            Complete(lease, answer);
        }
        catch (Exception) when (ct.IsCancellationRequested || !IsCurrent(lease))
        {
            FinishStopped(lease, JobStatus.Cancelled, "작업이 취소되었습니다.");
        }
        catch (Exception ex)
        {
            // Never commit arbitrary exception text from an HTTP handler or provider.
            var error = ex is IOException or UnauthorizedAccessException
                ? "작업 상태 저장 또는 연결에 실패했습니다." : "모델 응답 또는 작업 계획을 확인하세요.";
            FinishStopped(lease, JobStatus.Failed, error, currentWorkId);
        }
        finally
        {
            // A newer revision may have already replaced this lease.
            lock (_gate)
            {
                if (_active.TryGetValue(lease.SessionId, out var current)
                    && ReferenceEquals(current, lease))
                    _active.Remove(lease.SessionId);
            }
            lease.Cancellation.Dispose();
        }
    }

    private async Task<T> CallModelAsync<T>(RunLease lease, CancellationToken ct, Func<Task<T>> call)
    {
        await lease.ProviderGate.WaitAsync(ct).ConfigureAwait(false);
        Task<T>? pending = null;
        try
        {
            await _modelGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!IsCurrent(lease)) throw new OperationCanceledException("Superseded revision.");
                pending = call();
                var value = await pending.WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!IsCurrent(lease)) throw new OperationCanceledException("Superseded revision.");
                return value;
            }
            finally { _modelGate.Release(); }
        }
        finally
        {
            if (pending is null || pending.IsCompletedSuccessfully) lease.ProviderGate.Release();
            else _ = DrainAsync(pending, lease.ProviderGate);
        }
    }

    private static async Task DrainAsync(Task pending, SemaphoreSlim providerGate)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) { /* Caller handled the fault or stopped waiting. */ }
        finally { providerGate.Release(); }
    }

    private bool TryUpdate(RunLease lease, Func<JobInfo, JobInfo> update)
    {
        lock (_gate)
        {
            if (!IsCurrentLocked(lease, out var session))
                return false;
            lease.Cancellation.Token.ThrowIfCancellationRequested();
            ReplaceSessionLocked(session! with { Job = update(session!.Job!) });
        }
        Notify();
        return true;
    }

    private void Complete(RunLease lease, string answer)
    {
        lock (_gate)
        {
            if (!IsCurrentLocked(lease, out var session))
                return;
            lease.Cancellation.Token.ThrowIfCancellationRequested();
            // Job status and final answer are a single persistence transaction.
            ReplaceSessionLocked(session! with
            {
                Job = session!.Job! with { Status = JobStatus.Completed, Error = null },
                Messages = [.. session.Messages, NewMessage("assistant", answer)]
            });
            _active.Remove(lease.SessionId);
        }
        Notify();
    }

    private void FinishStopped(RunLease lease, JobStatus status, string error, Guid? workId = null)
    {
        bool changed = false;
        try
        {
            lock (_gate)
            {
                if (!IsCurrentLocked(lease, out var session)) return;
                var job = session!.Job!;
                if (status == JobStatus.Failed && workId is Guid id)
                    job = UpdateWork(job, id, work => work with { Status = WorkStatus.Failed, Error = error });
                changed = true;
                _active.Remove(lease.SessionId);
                CommitStopLocked(session, job, status, error);
            }
        }
        finally { if (changed) Notify(); }
    }

    private bool IsCurrent(RunLease lease)
    {
        lock (_gate)
            return IsCurrentLocked(lease, out _);
    }

    private bool IsCurrentLocked(RunLease lease, out SessionInfo? session)
    {
        session = _state.Sessions.FirstOrDefault(s => s.Id == lease.SessionId);
        return session?.Job is { } job && job.Id == lease.JobId && job.Revision == lease.Revision
            && IsActive(job.Status) && _active.TryGetValue(lease.SessionId, out var active)
            && ReferenceEquals(active, lease);
    }

    private static JobInfo UpdateWork(JobInfo job, Guid id, Func<WorkItemInfo, WorkItemInfo> f)
        => job with { Tasks = job.Tasks.Select(t => t.Id == id ? f(t) : t).ToArray() };

    private static JobInfo StopJob(JobInfo job, JobStatus status, string? error)
        => job with
        {
            Status = status,
            Error = error,
            Tasks = job.Tasks.Select(t => t.Status is WorkStatus.Pending or WorkStatus.Running
                ? t with { Status = WorkStatus.Cancelled }
                : t).ToArray()
        };

    private static bool IsActive(JobStatus status)
        => status is JobStatus.Planning or JobStatus.Running or JobStatus.Synthesizing;

    private static JobInfo? Clone(JobInfo? job)
        => job is null ? null : job with { Tasks = job.Tasks.ToArray() };

    private SessionInfo FindSessionLocked(Guid id)
        => _state.Sessions.FirstOrDefault(s => s.Id == id)
            ?? throw new ArgumentException("세션이 없습니다.", nameof(id));

    private void ReplaceSessionLocked(SessionInfo session)
        => CommitLocked(_state with
        {
            Sessions = _state.Sessions.Select(s => s.Id == session.Id ? session : s).ToArray()
        });

    private void CommitLocked(FluxSnapshot state)
    {
        _store.Save(state);
        _state = state;
    }

    private static MessageInfo NewMessage(string role, string content)
        => new(Guid.NewGuid(), role, content, DateTimeOffset.UtcNow);

    private static string Normalize(string value, int maximum, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("내용을 입력하세요.", paramName);
        value = value.Trim();
        if (value.Length > maximum)
            throw new ArgumentException($"최대 {maximum:N0}자까지 입력할 수 있습니다.", paramName);
        return value;
    }

    private static string TitleFromPrompt(string prompt)
    {
        var firstLine = prompt.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        return Clip(firstLine, 43, "…");
    }

    private static string Clip(string content, int limit, string suffix)
    {
        if (content.Length <= limit) return content;
        int end = limit - suffix.Length;
        if (end > 0 && char.IsHighSurrogate(content[end - 1])) end--;
        return content[..end] + suffix;
    }

    private static MessageInfo[] BoundHistory(MessageInfo[] messages)
    {
        // Only committed question/answer pairs enter the next request. Standalone
        // user messages belong to superseded, pending, failed or cancelled runs.
        const string suffix = "\n[이전 대화 일부 생략]";
        int remaining = MaxHistoryCharacters;
        var selected = new List<MessageInfo>(16);
        for (int i = messages.Length - 1; i > 0 && selected.Count < 16; i--)
        {
            if (messages[i].Role != "assistant" || messages[i - 1].Role != "user") continue;
            var answer = messages[i];
            var question = messages[--i];
            int available = remaining - question.Content.Length;
            if (available < answer.Content.Length && available <= suffix.Length) break;
            var content = Clip(answer.Content, available, suffix);
            selected.Add(answer with { Content = content });
            selected.Add(question);
            remaining -= question.Content.Length + content.Length;
            if (remaining <= 0) break;
        }
        selected.Reverse();
        return selected.ToArray();
    }

    private static WorkItemInfo[] ValidatePlan(IReadOnlyList<PlannedTask> plan)
    {
        if (plan is null || plan.Count == 0 || plan.Count > MaxTasks)
            throw new InvalidOperationException($"조정자가 1~{MaxTasks}개의 작업을 반환해야 합니다.");
        return plan.Select(task =>
        {
            if (task is null) throw new InvalidOperationException("잘못된 작업 계획입니다.");
            return new WorkItemInfo(Guid.NewGuid(),
                Normalize(task.Title, 120, "Title"),
                Normalize(task.Instruction, 8_000, "Instruction"),
                WorkStatus.Pending, null, null);
        }).ToArray();
    }

    private static string ValidateResult(string? value, string role)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{role}가 빈 응답을 반환했습니다.");
        if (value.Length > MaxResultLength)
            throw new InvalidOperationException($"{role} 응답이 너무 깁니다.");
        return value.Trim();
    }

    private static void SafeCancel(RunLease? lease)
    {
        if (lease != null) _ = CancelAsync(lease.Cancellation);
    }

    private static async Task CancelAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (AggregateException ex) { Debug.WriteLine(ex.GetType()); }
    }

    private void Notify()
    {
        if (Changed is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
    }
}
