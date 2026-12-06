using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Chat;

public sealed class ChatPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.chat";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddConnectionType<TelegramConnection, TelegramConnectionType>();
        plugin.AddConnectionType<SlackConnection, SlackConnectionType>();
    }
}
