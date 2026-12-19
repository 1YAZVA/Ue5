namespace GIG.AIBridge.Core;

/// <summary>Закрытый список разрешённых действий версии 0.1.0. Внешний текст не может расширить его.</summary>
public static class OperationPolicy
{
    private static readonly HashSet<string> MetaTools = new(StringComparer.Ordinal)
    {
        "call_tool", "describe_tools", "describe_toolsets", "list_toolsets"
    };

    private static readonly HashSet<string> SceneReads = new(StringComparer.Ordinal)
    {
        "EditorToolset.LevelToolset.GetCurrentLevel",
        "EditorToolset.LevelToolset.GetFolders",
        "EditorToolset.LevelToolset.FindActors"
    };

    public static IReadOnlySet<string> AllowedMetaTools => MetaTools;
    public static IReadOnlySet<string> AllowedSceneReads => SceneReads;

    public static void DemandMetaTool(string toolName)
    {
        if (!MetaTools.Contains(toolName)) throw new UnauthorizedAccessException($"MCP-метаинструмент '{toolName}' запрещён политикой версии 0.1.0.");
    }

    public static (string Toolset, string Tool) DemandSceneRead(string qualifiedName)
    {
        if (!SceneReads.Contains(qualifiedName)) throw new UnauthorizedAccessException($"Операция '{qualifiedName}' не входит в список безопасного чтения версии 0.1.0.");
        var split = qualifiedName.LastIndexOf('.');
        return (qualifiedName[..split], qualifiedName[(split + 1)..]);
    }
}
