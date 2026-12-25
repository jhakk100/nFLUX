namespace Flux.Core.Rooms;

/// <summary>Small file proposal syntax, not authority to execute or create files.</summary>
public static class ArtifactModelPrompt
{
    public const string Text = "\nAlternatively, to propose a few small NEW text/code files, suggest ONE fenced nflux-artifact block instead of a skill block. Use the opening and closing fences on lines by themselves, as follows:\n" +
        "```nflux-artifact\n{\"description\":\"brief\",\"files\":[{\"relativePath\":\"notes.md\",\"text\":\"Draft\"}]}\n```\n" +
        "Maximum 3 small files. Use only safe relative names for proposed new files and literal text, never existing filesystem paths, commands, approval flags, container settings, absolute paths, keys, or project destinations. User review is required; never claim files were created or executed. ";
}
