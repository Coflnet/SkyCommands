using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Newtonsoft.Json;

namespace Coflnet.Sky.Commands;
public class RecentFlipsCommand : Command
{
    // The result differs for authenticated sockets and must not enter the public cache.
    public override bool Cacheable => false;

    public override Task Execute(MessageData data)
    {
        var flipps = data.GetService<FlipperService>()?.Flipps.Take(50);
        flipps ??= [];
        try
        {
            if (data is SocketMessageData && data.UserId != 0)
            {
                flipps = data.GetService<FlipperService>().Flipps.Skip(50).Take(50);
                if (data.User.HasPremium)
                    flipps = data.GetService<FlipperService>().Flipps.Reverse().Skip(2).Take(50);
            }
        }
        catch (CoflnetException)
        {
            // no premium, continue
        }
        return data.SendBack(new MessageData("flips", JsonConvert.SerializeObject(flipps), A_MINUTE), cache: false);
    }
}