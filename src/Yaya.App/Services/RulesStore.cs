using System.IO;
using Serilog;
using Yaya.Core.Monitoring;

namespace Yaya.App.Services;

/// <summary>
/// 用户分类规则的本地存储（%LOCALAPPDATA%\Yaya\rules.json）。
/// 编解码交给 Core 的 <see cref="RulesFileCodec"/>：单条非法规则只丢该条，
/// 损坏/未知版本不阻塞启动，坏文件改名留证、高版本原样保留不覆盖。
/// </summary>
public static class RulesStore
{
    /// <summary>读取规则；文件不存在/损坏/版本过新时返回空列表（不崩、不覆盖坏文件）。</summary>
    public static IReadOnlyList<CategoryRule> Load(string dataDir)
    {
        var path = Path.Combine(dataDir, "rules.json");
        if (!File.Exists(path))
        {
            return Array.Empty<CategoryRule>();
        }

        try
        {
            var result = RulesFileCodec.Decode(File.ReadAllText(path));
            switch (result.Status)
            {
                case RulesFileStatus.Success:
                    if (result.DroppedCount > 0)
                    {
                        Log.Warning("rules.json 有 {Dropped} 条非法规则已丢弃（空值/超长/未定义枚举）",
                            result.DroppedCount);
                    }

                    return result.Rules;

                case RulesFileStatus.UnsupportedVersion:
                    // 高版本文件不改名、不覆盖：降级回旧版应用时仍可读回用户规则
                    Log.Warning("rules.json 版本 {Version} 高于当前支持的 {Current}，本次忽略用户规则",
                        result.Version, RulesFileCodec.CurrentVersion);
                    return Array.Empty<CategoryRule>();

                default:
                    Log.Warning("rules.json 读取失败，按空规则启动");
                    TryMoveCorruptFile(path);
                    return Array.Empty<CategoryRule>();
            }
        }
        catch (Exception ex)
        {
            // 读文件本身失败（占用/权限/编码）也按坏文件处理，绝不阻塞启动
            Log.Warning(ex, "rules.json 读取失败，按空规则启动");
            TryMoveCorruptFile(path);
            return Array.Empty<CategoryRule>();
        }
    }

    /// <summary>原子写：先写临时文件再替换；失败只记日志，不影响运行。</summary>
    public static void Save(string dataDir, IReadOnlyList<CategoryRule> rules)
    {
        var path = Path.Combine(dataDir, "rules.json");
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(temp, RulesFileCodec.Encode(rules));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "rules.json 写入失败（规则仍在本次运行内生效）");
            TryDelete(temp);
        }
    }

    private static void TryMoveCorruptFile(string path)
    {
        try
        {
            var corrupt = Path.Combine(
                Path.GetDirectoryName(path)!,
                $"rules.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Move(path, corrupt, overwrite: true);
            Log.Warning("rules.json 已改名为 {Corrupt}", corrupt);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "rules.json 坏文件改名失败");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件清理失败不影响主流程
        }
    }
}
