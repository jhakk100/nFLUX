namespace Flux.Core;

public sealed partial class FluxService
{
    private static void HandoffSupported(SessionInfo session)
    {
        if (session.Job != null || session.JobHistory.Length != 0 || session.Messages.Length != 0)
            throw new InvalidOperationException("Legacy job transcripts and active jobs are not supported by session handoff.");
    }

    /// <summary>Local classification only; never contacts or grants a remote peer.</summary>
    public void SetSessionShared(Guid sessionId,bool shared,bool userApproved=false)
    {
        if (!userApproved) throw new UnauthorizedAccessException();
        lock (_gate)
        {
            var session = FindSessionLocked(sessionId);
            HandoffSupported(session);
            if (_active.ContainsKey(sessionId)) throw new InvalidOperationException("Stop the active job first.");
            if (session.IsShared == shared) return;
            ReplaceSessionLocked(session with { IsShared = shared });
        }
        Notify();
    }

    internal SessionInfo HandoffExportIdentity(Guid sessionId)
    {
        lock (_gate)
        {
            var session = FindSessionLocked(sessionId);
            HandoffSupported(session);
            if (!session.IsShared) throw new InvalidOperationException("Move the selected session to Shared sessions before exporting.");
            if (_active.ContainsKey(sessionId)) throw new InvalidOperationException("Stop the active job first.");
            if (session.HandoffOriginDeviceId != null) return session;
            var origin = _state.HandoffDeviceId ?? Guid.NewGuid();
            session = session with { HandoffOriginDeviceId = origin };
            CommitLocked(_state with { HandoffDeviceId = origin,
                Sessions = _state.Sessions.Select(s => s.Id == session.Id ? session : s).ToArray() });
            return session;
        }
    }

    internal Guid HandoffTargetProject(Guid selectedProject,SessionHandoff handoff)
    {
        SessionHandoffCodec.Validate(handoff,true);
        lock (_gate)
        {
            var existing = _state.Sessions.FirstOrDefault(s => s.Id == handoff.SessionId);
            if (existing != null)
            {
                HandoffSupported(existing);
                if (!existing.IsShared || _active.ContainsKey(existing.Id) || existing.HandoffOriginDeviceId != handoff.OriginDeviceId ||
                    existing.Title != handoff.Title)
                    throw new InvalidOperationException("Session ID, origin or title conflict. Existing session is unchanged.");
                return existing.ProjectId;
            }
            if (!_state.Projects.Any(p => p.Id == selectedProject)) throw new ArgumentException("Select a local destination project.");
            return selectedProject;
        }
    }

    internal bool EnsureHandoffSession(Guid projectId,SessionHandoff handoff)
    {
        lock (_gate)
        {
            if (HandoffTargetProject(projectId,handoff) != projectId)
                throw new InvalidOperationException("Session destination changed.");
            if (_state.Sessions.Any(s => s.Id == handoff.SessionId)) return false;
            var item = new SessionInfo(handoff.SessionId,projectId,handoff.Title,[],null)
                { HandoffOriginDeviceId = handoff.OriginDeviceId, IsShared = true };
            CommitLocked(_state with { Sessions = [.. _state.Sessions,item] });
        }
        Notify();
        return true;
    }
}
