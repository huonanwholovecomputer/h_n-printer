using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows.Threading;
using System.Windows;
using Hn.Agent;
using Xunit;

namespace Hn.Desktop.Tests;

public class AgentLifecycleTests
{
    private static void RunScenario(string dir, ref Exception? failure)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        try
        {
            var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
            Assert.False(File.Exists(Path.Combine(dir, "agent_api.json")));
            var task = window.EnsureAgentApiAsync();
            var dispatcher = Dispatcher.CurrentDispatcher;
            task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
            var server = window.AgentApiServerForTest;
            Assert.NotNull(server);
            var stateFile = Path.Combine(dir, "agent_api.json");
            Assert.True(File.Exists(stateFile));
            var state = JsonNode.Parse(File.ReadAllText(stateFile))!.AsObject();
            var token = state["token"]!.GetValue<string>();
            Assert.True(token.Length >= 64);
            Assert.Equal("127.0.0.1", state["host"]!.GetValue<string>());
            Assert.Contains("127.0.0.1", server!.BaseUrl);
            using var client = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api")
            {
                Content = new StringContent("{\"op\":\"tabs.list\",\"params\":{}}", Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("X-Agent-Token", token);
            var httpFrame = new DispatcherFrame();
            var httpTask = client.SendAsync(request);
            httpTask.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => httpFrame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(httpFrame);
            using var response = httpTask.GetAwaiter().GetResult();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("\"tabs\"", response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            window.DisposeForSelfTest();
            Assert.False(File.Exists(stateFile));
        }
        catch (Exception exception) { failure = exception; }
    }

    [Fact]
    public void MainWindow_starts_agent_api_in_its_data_directory_and_removes_owned_state_on_dispose()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-agent-life-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Exception? inner = null;
            try { RunScenario(dir, ref inner); }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
            failure = inner;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
