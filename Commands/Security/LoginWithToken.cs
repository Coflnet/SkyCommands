using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Commands;
public class LoginWithToken : Command
{
    public override bool Cacheable => false;
    public override async Task Execute(MessageData data)
    {
        if (data is not SocketMessageData con)
            return;

        var token = NormalizeToken(data.GetAs<string>());
        var tokenService = data.GetService<TokenService>();

        if (!tokenService.TryGetSession(token, out var session))
        {
            await new SetGoogleIdCommand().Execute(data);
            return;
        }

        var user = await tokenService.GetSessionUser(session);
        if (user == null)
            throw new CoflnetException("user_not_found", "No user exists for this session");
        if (!await UserService.Instance.CanSignInUnderPriorAgreement(user))
            throw new CoflnetException(
                "terms_acceptance_required",
                "Accept the current SkyCofl agreement before completing sign in.");
        data.UserId = user.Id;
        con.Connection.AccountInfo = await SkyblockBackEnd.LoadAccountInfo(user.Id);
        con.Log($"User {user.Id} logged in with token");
        var internalToken = tokenService.CreateToken(user.Id, user.Email ?? "");
        await con.SendBack(data.Create("token", internalToken));
        await data.SendBack(data.Create("debug", user.Id));
    }

    private static string NormalizeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return token;
        if (token.StartsWith("Bearer ", System.StringComparison.OrdinalIgnoreCase))
            return token["Bearer ".Length..].Trim();
        return token.Trim();
    }
}
