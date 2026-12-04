// ─── 配置落盘 ──────────────────────────────────────────────────────────────
// 位置：<PluginConfigFolder>/QuickActions.json（由宿主分配给每个插件的独立配置目录）。
// 写法：先写 .tmp 再 File.Move(overwrite) —— 断电/杀进程时不会留下半截 JSON，
// 否则下次启动会静默回落默认值，用户会以为"设置没保存"。
//
// 不监听文件变化（第一阶段不需要）；设置页保存后由 SidebarService 主动 ApplySettings。

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClassIsland.QuickActions.Logging;

namespace ClassIsland.QuickActions.Settings;

public sealed class QuickActionsSettingsStore
{
    public const string FileName = "QuickActions.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string _folder;

    /// <param name="configFolder">宿主提供的插件配置目录；为空时退回到 %AppData%\ClassIsland.QuickActions（便于独立调试）。</param>
    public QuickActionsSettingsStore(string? configFolder)
    {
        _folder = string.IsNullOrWhiteSpace(configFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClassIsland.QuickActions")
            : configFolder;
    }

    public string FilePath => Path.Combine(_folder, FileName);

    public QuickActionsSettings Load()
    {
        var settings = new QuickActionsSettings();
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    settings = JsonSerializer.Deserialize<QuickActionsSettings>(json, Options) ?? settings;
                }
            }
        }
        catch (Exception ex)
        {
            PluginLog.Error($"读取 {FilePath} 失败，改用默认配置", ex);
            settings = new QuickActionsSettings();
        }

        settings.Normalize();
        return settings;
    }

    public bool TrySave(QuickActionsSettings settings)
    {
        try
        {
            settings.Normalize();
            Directory.CreateDirectory(_folder);

            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, FilePath, overwrite: true);
            PluginLog.Info($"配置已保存：edge={settings.Edge} width={settings.PanelWidth} height={settings.PanelHeight}");
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("保存配置失败（内存中的设置仍然生效）", ex);
            return false;
        }
    }
}
