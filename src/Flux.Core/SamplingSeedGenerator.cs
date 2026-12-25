using System.Security.Cryptography;

namespace Flux.Core;

public static class SamplingSeedGenerator
{
    public static int NewDistinct(IEnumerable<int?> used)
    {
        var excluded = used.Where(s => s.HasValue).Select(s => s!.Value).ToHashSet();
        for (int i = 0; i < 128; i++)
        {
            int seed = RandomNumberGenerator.GetInt32(int.MaxValue);
            if (excluded.Add(seed)) return seed;
        }
        throw new InvalidOperationException("Could not allocate a distinct sampling seed.");
    }
}
