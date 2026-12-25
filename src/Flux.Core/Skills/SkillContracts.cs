namespace Flux.Core.Skills;

public enum SkillRisk { LocalRead, LocalCreate, InternetRead, ExternalService, EngineCall }
public sealed record SkillInfo(string Id, string Name, string Description, SkillRisk Risk, bool Available, string? Requirement = null);
public sealed record SkillRequest(string SkillId, IReadOnlyDictionary<string,string> Arguments, bool UserApproved);
public sealed record SkillResult(bool Success, string Message, string? OutputPath = null);
public interface IFluxSkill
{
    SkillInfo Info { get; }
    Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken cancellationToken);
}
