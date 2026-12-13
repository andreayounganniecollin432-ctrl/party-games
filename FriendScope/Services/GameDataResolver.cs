using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace FriendScope.Services;

/// <summary>把游戏表里的 ID 翻译成名字，带缓存，避免每帧查表。</summary>
public sealed class GameDataResolver
{
    private readonly IDataManager data;
    private readonly Dictionary<ushort, string> worldCache = new();
    private readonly Dictionary<ushort, string> zoneCache = new();
    private readonly Dictionary<byte, string> jobCache = new();

    public GameDataResolver(IDataManager data)
    {
        this.data = data;
    }

    public string ResolveWorld(ushort worldId)
    {
        if (worldId == 0)
            return string.Empty;

        if (worldCache.TryGetValue(worldId, out var cached))
            return cached;

        var name = string.Empty;
        try
        {
            if (data.GetExcelSheet<World>().TryGetRow(worldId, out var row))
                name = row.Name.ExtractText();
        }
        catch
        {
            // 表还没加载完（登录瞬间）时不要炸，下次再查
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(name))
            name = $"未知服务器({worldId})";

        worldCache[worldId] = name;
        return name;
    }

    public string ResolveZone(ushort territoryId)
    {
        if (territoryId == 0 || territoryId == 65535)
            return string.Empty;

        if (zoneCache.TryGetValue(territoryId, out var cached))
            return cached;

        var name = string.Empty;
        try
        {
            if (data.GetExcelSheet<TerritoryType>().TryGetRow(territoryId, out var territory))
                name = territory.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }

        zoneCache[territoryId] = name;
        return name;
    }

    public string ResolveJob(byte jobId)
    {
        if (jobId == 0)
            return string.Empty;

        if (jobCache.TryGetValue(jobId, out var cached))
            return cached;

        var name = string.Empty;
        try
        {
            if (data.GetExcelSheet<ClassJob>().TryGetRow(jobId, out var job))
                name = job.Abbreviation.ExtractText();
        }
        catch
        {
            return string.Empty;
        }

        jobCache[jobId] = name;
        return name;
    }
}
