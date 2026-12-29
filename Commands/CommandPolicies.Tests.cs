using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Settings.Client.Api;
using Coflnet.Sky.Settings.Client.Client;
using Google.Apis.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Commands;

public class CommandPoliciesTests
{
    [TestCase("version")]
    [TestCase("getFlips")]
    [TestCase("fullSearch")]
    [TestCase("activeAuctions")]
    [TestCase("flipFilters")]
    public void PublicReadersAreStillAvailableOverHttp(string type) =>
        Assert.DoesNotThrow(() => Server.RequirePublicCommand(type));

    [TestCase("setGoogle")]
    [TestCase("subUpdates")]
    [TestCase("authCon")]
    [TestCase("subscriptions")]
    [TestCase("unsubscribeAll")]
    [TestCase("getCoflOwned")]
    [TestCase("updateConfig")]
    public void SocketAndAccountCommandsCannotUseTheHttpBridgeOrSharedCache(string type)
    {
        Assert.That(Server.IsPublicCommand(type), Is.False);
        var error = Assert.ThrowsAsync<CoflnetException>(
            () => Server.ExecuteWithCacheInternal(new MessageData { Type = type }));
        Assert.That(error.Slug, Is.EqualTo("socket_only"));
    }

    [Test]
    public void TierSpecificFlipsAreExcludedFromTheSharedCache() =>
        Assert.That(new RecentFlipsCommand().Cacheable, Is.False);

    [TestCase(false, "reader@example.test")]
    [TestCase(true, null)]
    public void LinkingRequiresAVerifiedGoogleEmail(bool verified, string email)
    {
        var payload = new GoogleJsonWebSignature.Payload { Email = email, EmailVerified = verified };
        var error = Assert.Throws<CoflnetException>(() => SetGoogleIdCommand.RequireVerifiedEmail(payload));
        Assert.That(error.Slug, Is.EqualTo("unverified_email"));
    }

    [Test]
    public void VerifiedGoogleEmailCanContinueToLinking() =>
        Assert.DoesNotThrow(() => SetGoogleIdCommand.RequireVerifiedEmail(new GoogleJsonWebSignature.Payload
        {
            Email = "reader@example.test",
            EmailVerified = true
        }));

    private class LoginMessage : SocketMessageData
    {
        public string Token;
        public override Task SendBack(MessageData data, bool cache = true)
        {
            if (data.Type == "token")
                Token = data.GetAs<string>();
            return Task.CompletedTask;
        }
    }

    [Test, NonParallelizable]
    public async Task RenewedSessionKeepsAccountIdAndUsesCurrentEmail()
    {
        var user = new GoogleUser { Id = 42, Email = "new@example.test", CreatedAt = new DateTime(2025, 1, 1) };
        var tokens = new TestTokenService(user);
        var message = new LoginMessage
        {
            Connection = new SkyblockBackEnd(),
            Data = JsonConvert.SerializeObject(tokens.CreateToken(user.Id, "old@example.test"))
        };
        var api = new Mock<ISettingsApi>();
        api.Setup(a => a.GetSettingWithHttpInfoAsync("42", "accountInfo", 0, default))
            .ReturnsAsync(new ApiResponse<string>(HttpStatusCode.NoContent, ""));
        using var services = new ServiceCollection().AddSingleton<TokenService>(tokens)
            .AddSingleton(new SettingsService(new ConfigurationManager(), NullLogger<SettingsService>.Instance, api.Object))
            .BuildServiceProvider();
        using var porter = new DiHandler.ServicePorter(services);
        try
        {
            await new LoginWithToken().Execute(message);
        }
        finally
        {
            DiHandler.ResetProvider();
        }
        Assert.That(tokens.ValidateToken(message.Token).FindFirst("userId")?.Value, Is.EqualTo("42"));
        Assert.That(tokens.GetEmailFromToken(message.Token), Is.EqualTo(user.Email));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PublishingRequestsFreshSettingsWithoutChangingTheSharedClient(bool wrapped)
    {
        const string settings = """{"minProfit":200,"maxCost":null}""";
        var config = new Configuration { BasePath = "http://settings.example.test" };
        var client = new Mock<IAsynchronousClient>(MockBehavior.Strict);
        client.Setup(c => c.GetAsync<string>("/Settings/{userId}/{settingKey}",
                It.Is<RequestOptions>(request => request.PathParameters["userId"] == "1"
                    && request.PathParameters["settingKey"] == "flipSettings"),
                It.Is<IReadableConfiguration>(configuration => configuration.BasePath == config.BasePath
                    && configuration.DefaultHeaders["Cache-Control"] == "no-cache"), CancellationToken.None))
            .ReturnsAsync(new ApiResponse<string>(HttpStatusCode.OK, wrapped ? JsonConvert.SerializeObject(settings) : settings));
        var api = new SettingsApi(Mock.Of<ISynchronousClient>(), client.Object, config);

        var snapshot = await UpdateConfigCommand.ReadSettingsForPublishing(api, "1");

        Assert.That(snapshot.MinProfit, Is.EqualTo(200));
        Assert.That(snapshot.MaxCost, Is.Zero);
        Assert.That(config.DefaultHeaders.ContainsKey("Cache-Control"), Is.False);
    }

    [Test]
    public void ProtectedSettingsCannotBePublished()
    {
        var error = Assert.Throws<CoflnetException>(
            () => UpdateConfigCommand.SettingsForPublishing(new FlipSettings { BlockExport = true }));
        Assert.That(error.Slug, Is.EqualTo("protected_config"));
    }

    [Test]
    public void MissingSettingsCannotBePublished()
    {
        var error = Assert.Throws<CoflnetException>(() => UpdateConfigCommand.SettingsForPublishing(null));
        Assert.That(error.Slug, Is.EqualTo("settings_not_loaded"));
    }

    [Test]
    public void PersonalSettingsCanBePublishedAsAnIndependentCopy()
    {
        var settings = new FlipSettings { MinProfit = 100 };
        var copy = UpdateConfigCommand.SettingsForPublishing(settings);
        Assert.That(copy, Is.Not.SameAs(settings));
        Assert.That(copy.MinProfit, Is.EqualTo(100));
    }
}
