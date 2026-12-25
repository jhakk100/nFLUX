using System.Collections.ObjectModel;

namespace Flux.Core.Skills;

/// <summary>
/// Skills are registered by trusted application code, not by model text. An owner
/// confirmation in the UI must precede UserApproved=true and bind the shown arguments.
/// </summary>
public sealed class SkillService
{
    private readonly Dictionary<string, IFluxSkill> _skills = new(StringComparer.Ordinal);

    public SkillService(IEnumerable<IFluxSkill>? additional = null)
    {
        foreach (var skill in new IFluxSkill[] { new ReadPdfSkill(), new CreatePdfSkill(),
            new InspectImageSkill(), new CreateImageSkill() })
            Add(skill);
        if (additional is not null)
            foreach (var skill in additional) Add(skill);
    }

    private void Add(IFluxSkill skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        var info = skill.Info ?? throw new ArgumentException("스킬 정보가 없습니다.");
        if (string.IsNullOrWhiteSpace(info.Id) || info.Id.Length > 120 || info.Id.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("유효하지 않은 스킬 ID입니다.");
        if (!_skills.TryAdd(info.Id, skill)) throw new ArgumentException($"중복 스킬 ID: {info.Id}");
    }

    public SkillInfo[] List() => _skills.Values.Select(s => s.Info).ToArray();

    public async Task<SkillResult> ExecuteAsync(SkillRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || request.SkillId is null || !_skills.TryGetValue(request.SkillId, out var skill))
            return new(false, "등록된 정확한 스킬 ID가 아닙니다.");
        if (!request.UserApproved)
            return new(false, "사용자 승인이 없어 실행하지 않았습니다.");
        if (!skill.Info.Available)
            return new(false, skill.Info.Requirement ?? "현재 사용할 수 없는 스킬입니다.");
        if (request.Arguments is null || request.Arguments.Count > 20)
            return new(false, "스킬 인수가 없거나 너무 많습니다.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in request.Arguments)
            {
                if (string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 100 ||
                    item.Value is null || item.Value.Length > 100_000 || !args.TryAdd(item.Key, item.Value))
                    return new(false, "유효하지 않은 스킬 인수입니다.");
            }
            // Copy arguments before the first await to avoid mutation after approval.
            var immutableRequest = request with { Arguments = new ReadOnlyDictionary<string, string>(args) };
            return await skill.ExecuteAsync(immutableRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(false, "스킬 실행을 취소했습니다.");
        }
        catch (SkillInputException ex)
        {
            return new(false, ex.Message);
        }
        catch (Exception)
        {
            // Backend exceptions may contain private paths, request bodies, or keys.
            return new(false, "스킬 실행에 실패했습니다. 파일 형식·권한·설정을 확인하세요.");
        }
    }
}

internal sealed class SkillInputException(string message) : Exception(message);

internal static class SkillArgs
{
    public static void Check(SkillRequest request, string expected, params string[] allowed)
    {
        if (request.SkillId != expected || !request.UserApproved)
            throw new SkillInputException("스킬 승인 정보가 일치하지 않습니다.");
        if (request.Arguments.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
            throw new SkillInputException("지원하지 않는 인수가 포함되어 있습니다.");
    }

    public static string Required(SkillRequest request, string key, int max, bool multiline = false)
    {
        if (!request.Arguments.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value) ||
            value.Length > max || value.Any(c => char.IsControl(c) && (!multiline || c is not ('\t' or '\r' or '\n'))))
            throw new SkillInputException($"{key} 인수를 입력해 주세요. 최대 {max:N0}자입니다.");
        return value;
    }

    public static int Integer(SkillRequest request, string key, int fallback, int min, int max)
    {
        if (!request.Arguments.TryGetValue(key, out var text)) return fallback;
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            || value < min || value > max)
            throw new SkillInputException($"{key} 값은 {min}~{max}의 정수여야 합니다.");
        return value;
    }
}
