using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hn.Core.Printing;

namespace Hn.Persistence;

public sealed class SavedWorkspaceFile
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("staged_path")] public string StagedPath { get; set; } = "";
    [JsonPropertyName("copies")] public string CopiesText { get; set; } = "1";
    [JsonPropertyName("duplex")] public string Duplex { get; set; } = "off";
    [JsonPropertyName("duplex_mode")] public string DuplexMode { get; set; } = "";
    [JsonPropertyName("page_range")] public string PageRange { get; set; } = "";
    [JsonPropertyName("simplex_pages")] public string SimplexPages { get; set; } = "";
    [JsonPropertyName("engine")] public string Engine { get; set; } = "";
    [JsonPropertyName("dpi")] public int Dpi { get; set; }
    [JsonPropertyName("image_orientation")] public string ImageOrientation { get; set; } = "auto";
    [JsonPropertyName("md_engine")] public string MdEngine { get; set; } = "";
    [JsonPropertyName("color_mode")] public string ColorMode { get; set; } = ColorModes.Default;
    [JsonPropertyName("collate")] public bool Collate { get; set; } = true;
    [JsonPropertyName("pages_per_sheet")] public int PagesPerSheet { get; set; } = 1;
    [JsonPropertyName("xlsx_options_json")] public string XlsxOptionsJson { get; set; } = "{}";
    [JsonPropertyName("ppt_options_json")] public string PptOptionsJson { get; set; } = "{}";
    [JsonPropertyName("blank_tail_exclude")] public bool BlankTailExclude { get; set; }
    [JsonPropertyName("bundle_id")] public string BundleId { get; set; } = "";
    [JsonPropertyName("remedy_pending")] public string RemedyPending { get; set; } = "";
    [JsonPropertyName("page_count")] public int? PageCount { get; set; }
    [JsonPropertyName("landscape_pages")] public List<int> LandscapePages { get; set; } = new();
}

public sealed class SavedWorkspaceTab
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("order_number")] public string OrderNumber { get; set; } = "";
    [JsonPropertyName("is_order_reserved")] public bool IsOrderReserved { get; set; }
    [JsonPropertyName("owner_name")] public string OwnerName { get; set; } = "";
    [JsonPropertyName("is_admin_print")] public bool IsAdminPrint { get; set; }
    [JsonPropertyName("delivery_enabled")] public bool DeliveryEnabled { get; set; }
    [JsonPropertyName("delivery_location")] public string DeliveryLocation { get; set; } = "";
    [JsonPropertyName("urgency")] public string Urgency { get; set; } = "低";
    [JsonPropertyName("cover_page_enabled")] public bool CoverPageEnabled { get; set; }
    [JsonPropertyName("remark")] public string Remark { get; set; } = "";
    [JsonPropertyName("files")] public List<SavedWorkspaceFile> Files { get; set; } = new();
}

public sealed class SavedWorkspaceState
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("selected_printer")] public string SelectedPrinter { get; set; } = "";
    [JsonPropertyName("global_dpi")] public int GlobalDpi { get; set; }
    [JsonPropertyName("stack_mode")] public bool StackMode { get; set; }
    [JsonPropertyName("auto_popup_print_list")] public bool AutoPopupPrintList { get; set; } = true;
    [JsonPropertyName("active_tab_index")] public int ActiveTabIndex { get; set; }
    [JsonPropertyName("tabs")] public List<SavedWorkspaceTab> Tabs { get; set; } = new();
}

/// <summary>
/// 工作区持久化（对齐 Python 重启恢复未完成标签页、所选打印机、全局 DPI、攒批开关与打印列表自动弹出）。
/// 原子写盘；文件损坏/缺失时返回 null 且不覆盖原文件。
/// </summary>
public static class WorkspaceStateStore
{
    public const string FileName = "workspace_state.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string PathForDataDirectory(string dataDirectory) =>
        Path.Combine(Path.GetFullPath(dataDirectory), FileName);

    public static SavedWorkspaceState? Load(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return null;
        var path = PathForDataDirectory(dataDirectory);
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<SavedWorkspaceState>(json, JsonOptions);
            NormalizeLoaded(state);
            return state;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>旧工作区文件缺 color_mode/collate/pages_per_sheet 时保留属性默认值，并归一显式写坏的颜色/N-up。</summary>
    private static void NormalizeLoaded(SavedWorkspaceState? state)
    {
        if (state?.Tabs is null)
        {
            return;
        }

        foreach (var tab in state.Tabs)
        {
            if (tab?.Files is null)
            {
                continue;
            }

            foreach (var file in tab.Files)
            {
                if (file is null)
                {
                    continue;
                }

                file.ColorMode = ColorModes.Normalize(file.ColorMode);
                file.PagesPerSheet = NupLayout.NormalizePagesPerSheet(file.PagesPerSheet);
                if (string.IsNullOrWhiteSpace(file.PptOptionsJson))
                {
                    file.PptOptionsJson = "{}";
                }
            }
        }
    }

    public static void Save(string dataDirectory, SavedWorkspaceState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(state);
        var path = PathForDataDirectory(dataDirectory);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }
}
