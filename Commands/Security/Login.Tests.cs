using System;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Google.Apis.Auth;
using Newtonsoft.Json;
using NUnit.Framework;
using RestSharp;

namespace Coflnet.Sky.Commands;

public class LoginTests
{
    private readonly InMemoryTokenService shared = new(InMemoryTokenService.User(1), InMemoryTokenService.User(2));

    [Test]
    public async Task OldSessionIsRenewedWithTheUserId()
    {
        await AssertRenewsForSecondUser(new InMemoryTokenService(InMemoryTokenService.User(2)), InMemoryTokenService.OldToken());
    }

    [Test]
    public async Task NewSessionStaysOnItsAccountWhenTheEmailIsShared()
    {
        await AssertRenewsForSecondUser(shared, shared.CreateToken(2, InMemoryTokenService.SharedEmail));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AmbiguousOrMalformedSessionDoesNotLogIn(bool malformed)
    {
        DiHandler.OverrideService<TokenService, TokenService>(shared);
        var token = malformed ? InMemoryTokenService.TokenWithIds("abc") : InMemoryTokenService.OldToken();
        var data = new SocketMessageData { Connection = new SkyblockBackEnd(), Data = JsonConvert.SerializeObject(token) };

        var error = Assert.ThrowsAsync<CoflnetException>(() => new LoginWithToken().Execute(data));

        Assert.That(error.Slug, Is.EqualTo("invalid_token"));
        Assert.That(error.Message, Does.Contain("clearly belong to one account"));
        Assert.That(Assert.Throws<CoflnetException>(() => _ = data.UserId).Slug, Is.EqualTo("user_not_set"));
    }

    [Test]
    public async Task GoogleLoginFindsTheAccountBySubjectWhenTheDatabaseCallFails()
    {
        var command = new FailingDatabaseLogin { BySubject = InMemoryTokenService.User(2) };

        Assert.That((await command.GetOrCreateUser(GoogleToken())).Id, Is.EqualTo(2));
    }

    [Test]
    public void GoogleLoginNeverOpensAnAccountWithAnotherSubject()
    {
        AssertGoogleLoginFails(new FailingDatabaseLogin());
        AssertGoogleLoginFails(new FailingDatabaseLogin { BySubject = InMemoryTokenService.User(1) });
        AssertGoogleLoginFails(new FailingDatabaseLogin { FromIndexer = InMemoryTokenService.User(1) });
    }

    private async Task AssertRenewsForSecondUser(TokenService sessions, string token)
    {
        sessions.TryGetSession(token, out var session);
        var (user, renewed) = await LoginWithToken.RenewSession(sessions, session);

        Assert.That(user.Id, Is.EqualTo(2));
        shared.TryGetSession(renewed, out var renewedSession);
        Assert.That((await shared.GetSessionUser(renewedSession)).Id, Is.EqualTo(2));
    }

    private static void AssertGoogleLoginFails(SetGoogleIdCommand command)
    {
        var error = Assert.ThrowsAsync<CoflnetException>(() => command.GetOrCreateUser(GoogleToken()));
        Assert.That(error.Slug, Is.EqualTo("user_creation_failed"));
    }

    private static GoogleJsonWebSignature.Payload GoogleToken() =>
        new() { Subject = "subject-2", Email = InMemoryTokenService.SharedEmail, EmailVerified = true };

    private class FailingDatabaseLogin : SetGoogleIdCommand
    {
        public GoogleUser BySubject;
        public GoogleUser FromIndexer;

        protected override GoogleUser GetOrCreateLocally(GoogleJsonWebSignature.Payload token) =>
            throw new InvalidOperationException("database unavailable");

        protected override GoogleUser FindBySubject(string subject) =>
            BySubject ?? throw new UserNotFoundException(subject);

        protected override Task<RestResponse<GoogleUser>> CreateThroughIndexer(GoogleJsonWebSignature.Payload token) =>
            Task.FromResult(new RestResponse<GoogleUser>(new RestRequest()) { Data = FromIndexer });
    }
}
