namespace Flux.Core.Rooms;

/// <summary>Offline, deterministic turn simulation. Never opens a model connection.</summary>
public sealed class RoomDemoProvider : IChatRoomProvider, IRoomSamplingSeedSupport
{
    public bool IsSamplingSeedUnsupported(RoomTurnRequest request) => true;
    public string Name => "데모 · 오프라인 협업 시뮬레이션";

    public async Task<string> RespondAsync(RoomTurnRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RoomTurnContext.Validate(request);
        await Task.Delay(350, cancellationToken).ConfigureAwait(false);

        var previous = RoomTurnContext.History(request).LastOrDefault();
        var completed = RoomTurnContext.Completed(request).LastOrDefault();
        var reference = previous is null
            ? completed is null ? "첫 발언을 시작합니다."
                : $"같은 세션의 이전 완료 결정 «{RoomTurnContext.Clip(completed.FinalDecision, 100)}»을 참고하는 단계입니다."
            : $"앞선 {previous.Author}의 발언 «{RoomTurnContext.Clip(previous.Content, 100)}»을 참고하는 단계입니다.";
        var speaker = request.Speaker;
        var heading = $"[데모 · 실제 AI 추론 없음] {speaker.Name} · {request.Round}라운드";
        var goal = RoomTurnContext.Clip(request.Goal, 160);
        if (!request.IsModerator)
            return $"{heading}\n{reference}\n«{goal}»에 대해 {RoomTurnContext.Clip(speaker.Role, 80)} 관점에서 검토하는 예시입니다.";

        var next = request.DecisionMode == RoomDecisionMode.UserApproval
            ? "사용자가 제안을 승인하거나 수정할 수 있습니다."
            : "자율 모드의 결정 처리 흐름을 시뮬레이션합니다.";
        return $"{heading}\n{reference}\n중재자 제안 예시 · «{goal}»의 범위와 완료 기준을 먼저 정리합니다. {next}";
    }
}
