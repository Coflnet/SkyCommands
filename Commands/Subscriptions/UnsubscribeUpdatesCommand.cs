using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Coflnet.Sky.Commands;

/// <summary>
/// Stops the live updates of the current websocket connection (see <see cref="SubscribeUpdatesCommand"/>).
/// A subscription made with a newer message id than this request is kept, so a reordered unsubscribe can't cancel it.
/// Clients that never send it keep working, the subscription is then dropped on the next subscribe or when the socket closes.
/// </summary>
public class UnsubscribeUpdatesCommand : Command
{
    public override bool Cacheable => false;

    public override async Task Execute(MessageData data)
    {
        if (data is not SocketMessageData socketData)
            throw new CoflnetException("invalid_protocol", "This is a socket command");
        data.GetService<LiveUpdateService>().Unsubscribe(socketData.Connection, data.mId);
        await data.Ok();
    }
}
