using System.Net.Http;
using System.Threading.Tasks;

namespace AutoHunt.Services;

/// <summary>
/// 分区数据同步的下载器：只负责 HTTP 拉取，不碰任何游戏状态。
/// 单独放在普通（非 unsafe）类里，是因为 InstanceController 是 unsafe 类，unsafe 上下文里不允许 await。
/// 下载结果通过回调交回，由主循环统一解析套用。
/// </summary>
internal static class InstanceMapSyncService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static bool busy;

    /// <summary>是否正在下载。</summary>
    public static bool Busy => busy;

    /// <summary>异步下载文本。成功回调 onOk(text)，失败回调 onError(原因)；都在后台线程触发。</summary>
    public static async void Fetch(string url, Action<string> onOk, Action<string> onError)
    {
        if (busy)
        {
            onError("同步正在进行中");
            return;
        }
        busy = true;
        try
        {
            var text = await Http.GetStringAsync(url).ConfigureAwait(false);
            onOk?.Invoke(text);
        }
        catch (Exception e)
        {
            onError?.Invoke(e.Message);
        }
        finally
        {
            busy = false;
        }
    }
}
