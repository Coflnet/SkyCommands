using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared;
using Google.Apis.Auth;
using Prometheus;

namespace Coflnet.Sky.Commands
{
    public class SetGoogleIdCommand : Command
    {
        public override bool Cacheable => false;
        Counter loginCount = Metrics.CreateCounter("loginCount", "How often the login was executed (with a googleid)");
        public override async Task Execute(MessageData data)
        {
            GoogleJsonWebSignature.Payload token;
            try
            {
                token = await ValidateToken(NormalizeToken(data.GetAs<string>()));
            }
            catch (Exception e)
            {
                data.LogError(e, "login error");
                throw new CoflnetException("invalid_token", e?.InnerException?.Message ?? e?.Message);
            }

            RequireVerifiedEmail(token);
            var user = await GetOrCreateUser(token);
            if (!await UserService.Instance.CanSignInUnderPriorAgreement(user))
                throw new CoflnetException(
                    "terms_acceptance_required",
                    "Accept the current SkyCofl agreement before completing sign in.");
            data.UserId = user.Id;
            try
            {
                if (data is not SocketMessageData con)
                    return;
                con.Connection.AccountInfo = await SkyblockBackEnd.LoadAccountInfo(user.Id);
                var accountInfo = con.Connection.AccountInfo;
                var email = user.Email ?? token.Email;
                if (string.IsNullOrWhiteSpace(email))
                    throw new CoflnetException("missing_email", "The Google token did not include an email address");
                var internalToken = data.GetService<TokenService>().CreateToken(user.Id, email);
                await con.SendBack(data.Create("token", internalToken));
                Console.WriteLine($"User {user.Id} logged in");
                if (string.IsNullOrEmpty(accountInfo.Value.Locale))
                {
                    accountInfo.Value.Locale = token.Locale;
                    await accountInfo.Update();
                }
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "loading flip settings on login");
                await data.Ok();
            }
            loginCount.Inc();
        }

        public static Task<GoogleJsonWebSignature.Payload> ValidateToken(string token) =>
            GoogleJsonWebSignature.ValidateAsync(token, new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = ["570302890760-nlkgd99b71q4d61am4lpqdhen1penddt.apps.googleusercontent.com"]
            });

        internal static void RequireVerifiedEmail(GoogleJsonWebSignature.Payload token)
        {
            if (token.EmailVerified != true || string.IsNullOrWhiteSpace(token.Email))
                throw new CoflnetException("unverified_email", "Sign in with a Google account that has a verified email address.");
        }

        private static async Task<GoogleUser> GetOrCreateUser(GoogleJsonWebSignature.Payload token)
        {
            try
            {
                var user = UserService.Instance.GetOrCreateUser(token.Subject, token.Email);
                if (user != null)
                    return user;
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "failed to get or create google user locally");
            }

            var existingUser = await TryFindExistingUser(token);
            if (existingUser != null)
                return EnsureUserEmail(existingUser, token);

            var request = new RestRequest("user", Method.Post).AddJsonBody(new GoogleUser() { GoogleId = token.Subject, Email = token.Email });
            var response = await IndexerClient.Client.ExecuteAsync<GoogleUser>(request);
            if (response?.Data != null)
            {
                Console.WriteLine("created new user " + response.Data.Id);
                return EnsureUserEmail(response.Data, token);
            }

            existingUser = await TryFindExistingUser(token);
            if (existingUser != null)
                return EnsureUserEmail(existingUser, token);

            throw new CoflnetException("user_creation_failed", response?.ErrorMessage ?? response?.StatusDescription ?? response?.StatusCode.ToString() ?? "Could not load or create a user for this Google account");
        }

        private static async Task<GoogleUser> TryFindExistingUser(GoogleJsonWebSignature.Payload token)
        {
            try
            {
                var user = UserService.Instance.GetUser(token.Subject);
                if (user != null)
                    return user;
            }
            catch (Exception)
            {
            }

            if (string.IsNullOrWhiteSpace(token.Email))
                return null;

            try
            {
                return await UserService.Instance.GetUserByEmail(token.Email);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static GoogleUser EnsureUserEmail(GoogleUser user, GoogleJsonWebSignature.Payload token)
        {
            if (string.IsNullOrWhiteSpace(token.Email) || string.Equals(user.Email, token.Email, StringComparison.OrdinalIgnoreCase))
                return user;

            try
            {
                var updatedUser = UserService.Instance.GetOrCreateUser(token.Subject, token.Email);
                if (updatedUser != null)
                    return updatedUser;
            }
            catch (Exception)
            {
            }

            user.Email = token.Email;
            return user;
        }

        private static string NormalizeToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return token;
            if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return token["Bearer ".Length..].Trim();
            return token.Trim();
        }
    }
}
