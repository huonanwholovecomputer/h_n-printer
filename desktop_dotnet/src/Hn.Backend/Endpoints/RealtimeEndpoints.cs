using Hn.Backend.Realtime;

namespace Hn.Backend.Endpoints;

/// <summary>P4-04 原生 WebSocket 端点（/ws/printer）：认证只走请求头，token 不进 URL。</summary>
public static class RealtimeEndpoints
{
    public static void Map(WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Map("/ws/printer", branch =>
        {
            branch.Run(async context =>
            {
                var hub = context.RequestServices.GetRequiredService<RealtimeHub>();
                await hub.HandleAsync(context).ConfigureAwait(false);
            });
        });
    }
}
