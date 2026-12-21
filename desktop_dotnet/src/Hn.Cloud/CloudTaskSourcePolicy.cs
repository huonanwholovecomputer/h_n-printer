namespace Hn.Cloud;

/// <summary>云端任务自动打印/转换的 COM 来源闸门（对齐 86f498b）：只有管理员上传的任务允许 Word/WPS COM；缺失/普通用户一律禁止。</summary>
public static class CloudTaskSourcePolicy
{
    public static bool ComAllowed(CloudPrintTask? task) => task is not null && task.UploaderIsAdmin;
}
