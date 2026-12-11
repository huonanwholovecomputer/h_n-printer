using System.Globalization;
using System.Runtime.CompilerServices;

namespace Hn.Core.Tests;

/// <summary>
/// 第二班 C（区域/文化矩阵）：用环境变量 <c>HN_TEST_CULTURE</c> 强制整个测试进程的
/// <see cref="CultureInfo.CurrentCulture"/>，默认不设置（不影响日常开发）。
///
/// 为什么需要：定价的「算式文本」和 JSON 数字往返都可能被当前区域影响
/// （德语小数点是 <c>,</c>、阿拉伯语可能用本地数字）。验收要求同一套测试在
/// de-DE / ar-SA / zh-CN 下都必须绿 —— 红了就说明某处漏了 InvariantCulture。
/// </summary>
internal static class CultureBootstrap
{
    [ModuleInitializer]
    internal static void Apply()
    {
        var name = Environment.GetEnvironmentVariable("HN_TEST_CULTURE");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var culture = CultureInfo.GetCultureInfo(name);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
