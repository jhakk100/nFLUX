using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Flux.Core.Providers;

/// <summary>Offline simulation of the collaboration workflow. Does not perform real inference.</summary>
public sealed class DemoModelProvider : IModelProvider
{
    public string Name => "데모 · 오프라인 시뮬레이션";

    public async Task<IReadOnlyList<PlannedTask>> PlanAsync(PlanRequest request, CancellationToken ct)
    {
        await Task.Delay(350, ct).ConfigureAwait(false);
        return new PlannedTask[]
        {
            new("요구사항 정리", "요구사항과 목표를 검토하는 단계"),
            new("실행 방법 검토", "가능한 접근법과 필요한 조건을 검토하는 단계"),
            new("결과 검증", "완료 조건과 남은 위험을 검토하는 단계")
        };
    }

    public async Task<string> ExecuteAsync(WorkerRequest request, CancellationToken ct)
    {
        await Task.Delay(650, ct).ConfigureAwait(false);
        return $"[데모 · 실제 AI 추론 없음] {request.Task.Title} 단계가 실행되었습니다.\n" +
               $"역할: {request.Task.Instruction}\n" +
               "이 결과는 상태 이동을 확인하기 위한 예시이며, 실제 조사·분석·실행 결과가 아닙니다.";
    }

    public async Task<string> SynthesizeAsync(SynthesisRequest request, CancellationToken ct)
    {
        await Task.Delay(350, ct).ConfigureAwait(false);
        var rows = string.Join("\n", request.Tasks.Select(task => $"• {task.Title}: {task.Status}"));
        return "[데모 완료 · 실제 AI 답변 아님]\n" +
               "메인 조정자가 작업 분배 → 보조 작업 → 결과 통합의 흐름을 시뮬레이션했습니다.\n\n" +
               rows +
               "\n\n실제 모델 답변을 받으려면 설정에서 로컬 모델 연결을 지정하고 새 작업을 시작하세요.";
    }
}
