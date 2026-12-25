using Flux.Core;
using Flux.Core.Rooms;
using Flux.Desktop.Localization;

namespace Flux.Desktop;

public sealed record ProjectRosterEntry(ProjectChild Child, string? Model, string Status, bool Pending)
{
    internal string? Caption { get; init; }
    internal string DisplayTitle => Caption ?? SessionRoleTag.Display(Child.RoleTag, Child.Title);
    internal bool Ready { get; init; }
}
public sealed record ProjectRosterView(ProjectRosterEntry[] Members, int PreviousOnly, bool Active)
{
    internal string Summary(Guid moderator)
    {
        var missing = Members.Count(m => string.IsNullOrWhiteSpace(m.Model));
        var summary = UiLocale.F("세션 {0} · 모델 준비 {1}/{0}", "Sessions {0} · Models ready {1}/{0}",
            Members.Length, Members.Count(m => m.Ready));
        if (missing > 0) summary += UiLocale.F(" · 모델 미설정 {0}", " · Unconfigured {0}", missing);
        if (!Members.Any(m => m.Child.SessionId == moderator))
            summary += UiLocale.F(" · 중재자 미지정", " · Moderator needed");
        return summary;
    }

    public static ProjectRosterView Build(ProjectChildRoster roster,RoomState execution,
        Func<Guid,string?> sessionModel, Func<Guid,string,string> describeModel)
    {
        if(roster.IsPersonal || roster.ProjectId!=execution.ProjectId)
            throw new ArgumentException("Project roster scope mismatch.");
        var bound=execution.Config.Members.Where(m=>m.BoundSessionId.HasValue).ToDictionary(m=>m.BoundSessionId!.Value);
        var active=execution.Phase is RoomPhase.WaitingForModel or RoomPhase.AwaitingUser or RoomPhase.Interrupted ||
            execution.FailedTurn!=null;
        var ids=roster.Children.Select(c=>c.SessionId).ToHashSet();
        var entries=roster.Children.Select(c=>
        {
            bound.TryGetValue(c.SessionId,out var member);
            var explicitModel=member?.Model;
            var model=execution.Config.AutoRoster?sessionModel(c.SessionId):!string.IsNullOrWhiteSpace(explicitModel) && !string.Equals(explicitModel,"demo",StringComparison.OrdinalIgnoreCase)
                ? explicitModel : sessionModel(c.SessionId);
            string status=string.IsNullOrWhiteSpace(model)?UiLocale.F("모델 미설정","Model unconfigured"):describeModel(c.SessionId,model);
            bool pending=active && (member==null || member.Name!=c.RoleTag || member.SamplingSeed!=c.SamplingSeed || execution.Config.AutoRoster && member.Model!=model);
            return new ProjectRosterEntry(c,model,status,pending);
        }).ToArray();
        return new(entries,execution.Config.Members.Count(m=>!m.BoundSessionId.HasValue||!ids.Contains(m.BoundSessionId.Value)),active);
    }
}
