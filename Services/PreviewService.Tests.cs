using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Items.Client.Api;
using Coflnet.Sky.Items.Client.Client;
using Coflnet.Sky.Items.Client.Model;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Commands.Services
{
    public class PreviewServiceTests
    {
        private const string HeadRenderBase = "http://crafatar:3000";
        private const string SkycryptBase = "https://static.coflnet.com/sky/skycrypt";
        private const string AnimatedIcon = "https://static.coflnet.com/sky/icons/ITEM-abcd.gif";
        private const string TestGif = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";
        private const string TestPng = "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAQAAAAAYLlVAAAAOUlEQVR42u3OIQEAAAACIP1/2hkWWEBzVgEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAYF3YDicAEE8VTiYAAAAAElFTkSuQmCC";

        [TestCase(AnimatedIcon, true)]
        [TestCase(AnimatedIcon + "?v=2", true)]
        [TestCase("https://static.coflnet.com/sky/icons/ITEM.png", false)]
        [TestCase("https://static.coflnet.com/sky/skycrypt/ITEM.gif", false)]
        [TestCase("https://static.coflnet.com/sky/icons/../ITEM.gif", false)]
        [TestCase("https://static.coflnet.com.example/sky/icons/ITEM.gif", false)]
        public async Task PrefersOnlyOfficialAnimatedIcons(string url, bool animated)
        {
            var api = new Mock<IItemsApi>(MockBehavior.Strict);
            api.Setup(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Item> { new() { Tag = "ITEM", IconUrl = url } });
            using var proxy = Proxy(source => source.Contains("/api/item/") ? ImageResponse() : GifResponse());
            var previewService = new PreviewService(new ConfigurationBuilder().Build(), api.Object, proxy);

            var preview = await previewService.GetItemPreview("ITEM", false, 64);
            Assert.Multiple(() =>
            {
                Assert.That(preview.MimeType, Is.EqualTo(animated ? "image/gif" : "image/png"));
                Assert.That(preview.ImageUrl, Is.EqualTo(animated ? url : SkycryptBase + "/api/item/ITEM"));
            });
        }

        [TestCase(HttpStatusCode.NotFound, "image/gif")]
        [TestCase(HttpStatusCode.OK, "image/png")]
        [TestCase(HttpStatusCode.OK, "image/gif")]
        public async Task FallsBackToMirrorWhenAnimationIsUnavailable(HttpStatusCode status, string contentType)
        {
            var api = new Mock<IItemsApi>(MockBehavior.Strict);
            api.Setup(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Item> { new() { Tag = "ITEM", IconUrl = AnimatedIcon } });
            using var proxy = Proxy(source => source == AnimatedIcon ? ImageResponse(status, contentType) : ImageResponse());
            var previewService = new PreviewService(new ConfigurationBuilder().Build(), api.Object, proxy);

            var preview = await previewService.GetItemPreview("ITEM", false, 64);
            Assert.That(preview.ImageUrl, Is.EqualTo(SkycryptBase + "/api/item/ITEM"));
            Assert.That(preview.Image, Is.EqualTo(TestPng));
        }

        [Test]
        public async Task CoalescesCatalogRequestsAndCachesFailure()
        {
            var catalog = new TaskCompletionSource<List<Item>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var api = new Mock<IItemsApi>(MockBehavior.Strict);
            api.Setup(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>())).Returns(catalog.Task);
            using var proxy = Proxy(_ => ImageResponse());
            var previewService = new PreviewService(new ConfigurationBuilder().Build(), api.Object, proxy);

            var pending = Enumerable.Range(0, 4).Select(i => previewService.GetItemPreview("ITEM" + i, false, 64)).ToArray();
            catalog.SetException(new HttpRequestException("Items API unavailable"));
            var previews = await Task.WhenAll(pending);
            var next = await previewService.GetItemPreview("ANOTHER_ITEM", false, 64);

            api.Verify(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(previews.Select(preview => preview.Image).Append(next.Image), Is.All.EqualTo(TestPng));
        }

        [Test]
        public async Task UnavailableAnimationWithNoMirrorUsesTheExistingFallback()
        {
            const string tag = "ESSENCE_FOREST";
            var api = new Mock<IItemsApi>(MockBehavior.Strict);
            api.Setup(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Item> { new() { Tag = tag, IconUrl = AnimatedIcon } });
            api.Setup(client => client.ItemItemTagGetWithHttpInfoAsync(tag, true, 0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApiResponse<Item>(HttpStatusCode.OK, new Item { Tag = tag, IconUrl = AnimatedIcon }));
            using var proxy = Proxy(source => source.StartsWith("https://mc-heads.net/")
                ? ImageResponse() : ImageResponse(HttpStatusCode.NotFound));
            var previewService = new PreviewService(new ConfigurationBuilder().Build(), api.Object, proxy);

            var preview = await previewService.GetItemPreview(tag, false, 64);

            Assert.That(preview.ImageUrl, Does.StartWith("https://mc-heads.net/head/"));
            Assert.That(preview.MimeType, Is.EqualTo("image/png"));
        }

        [Test]
        public async Task VanillaUsesStoredIconWithoutFetchingCatalog()
        {
            const string url = "https://static.coflnet.com/sky/icons/ITEM";
            var api = new Mock<IItemsApi>(MockBehavior.Strict);
            api.Setup(client => client.ItemItemTagGetWithHttpInfoAsync("ITEM", true, 0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApiResponse<Item>(HttpStatusCode.OK, new Item { Tag = "ITEM", IconUrl = url }));
            using var proxy = Proxy(_ => ImageResponse());
            var previewService = new PreviewService(new ConfigurationBuilder().Build(), api.Object, proxy);

            var preview = await previewService.GetItemPreview("ITEM", true, 64);

            Assert.That(preview.ImageUrl, Is.EqualTo(url));
            api.Verify(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task PublishedPackReplacesPaperEvenWithStaleItemMetadata(bool vanilla)
        {
            const string tag = "SOGGY_SKULL";
            const string paper = SkycryptBase + "/api/item/PAPER";
            const string packed = "https://static.coflnet.com/sky/icons/" + tag;
            var api = new Mock<IItemsApi>(MockBehavior.Strict);
            api.Setup(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Item>());
            api.Setup(client => client.ItemItemTagGetWithHttpInfoAsync(tag, true, 0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApiResponse<Item>(HttpStatusCode.OK, new Item { Tag = tag, IconUrl = paper }));
            bool published = false;
            using var proxy = Proxy(source => source == paper || (source == packed && published)
                ? ImageResponse() : ImageResponse(HttpStatusCode.NotFound));
            var service = new PreviewService(new ConfigurationBuilder().Build(), api.Object, proxy);

            var fallback = await service.GetItemPreview(tag, vanilla);
            Assert.That(fallback.ImageUrl, Is.EqualTo(paper));
            Assert.That(IconResolver.GetCachePolicy(fallback, false), Is.EqualTo(("public,max-age=300", TimeSpan.FromMinutes(5))));

            published = true;
            var replacement = await service.GetItemPreview(tag, vanilla);
            Assert.That(replacement.ImageUrl, Is.EqualTo(packed));
            Assert.That(IconResolver.GetCachePolicy(replacement, false),
                Is.EqualTo(("public,max-age=31536000", TimeSpan.FromDays(0.1))));
        }

        [Test]
        public async Task KnownPaperItemChecksPackBeforeSuccessfulMirror()
        {
            const string tag = "SOGGY_SKULL";
            const string packed = "https://static.coflnet.com/sky/icons/" + tag;
            var api = new Mock<IItemsApi>(MockBehavior.Strict);
            api.Setup(client => client.ItemsGetAsync(0, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Item> { new() { Tag = tag, MinecraftType = "PAPER" } });
            bool published = false;
            using var proxy = Proxy(source => source == packed && !published ? GifResponse() : ImageResponse());
            var service = new PreviewService(new ConfigurationBuilder().Build(), api.Object, proxy);

            var fallback = await service.GetItemPreview(tag, false);
            Assert.That(fallback.ImageUrl, Is.EqualTo(SkycryptBase + "/api/item/" + tag));
            Assert.That(fallback.IsPaperFallback, Is.True);

            published = true;
            var replacement = await service.GetItemPreview(tag, false);
            Assert.That(replacement.ImageUrl, Is.EqualTo(packed));
            Assert.That(replacement.IsPaperFallback, Is.False);
        }

        private static RestClient Proxy(Func<string, HttpResponseMessage> respond) =>
            new(new HttpClient(new ProxyHandler(respond)) { BaseAddress = new Uri("http://imgproxy") }, disposeHttpClient: true);

        private static HttpResponseMessage GifResponse() => ImageResponse(HttpStatusCode.OK, "image/gif", TestGif);

        private static HttpResponseMessage ImageResponse(HttpStatusCode status = HttpStatusCode.OK, string contentType = "image/png", string body = TestPng)
        {
            var content = new ByteArrayContent(Convert.FromBase64String(body));
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            return new HttpResponseMessage(status) { Content = content };
        }

        private sealed class ProxyHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(respond(Uri.UnescapeDataString(request.RequestUri.PathAndQuery.Split("/plain/", 2)[1])));
        }

        [TestCase("https://textures.minecraft.net/texture/abc123")]
        [TestCase("http://textures.minecraft.net/texture/abc123")]
        public void ConvertTextureUrlToSkull_BuildsCrafatarRenderUrl(string textureUrl)
        {
            var url = PreviewService.ConvertTextureUrlToSkull(HeadRenderBase, textureUrl);

            Assert.That(url, Is.EqualTo("http://crafatar:3000/renders/head/abc123?overlay"));
        }

        [Test]
        public void ConvertMcHeadsUrlToRenderUrl_BuildsCrafatarRenderUrl()
        {
            var url = PreviewService.ConvertMcHeadsUrlToRenderUrl(HeadRenderBase,
                "https://mc-heads.net/head/e019ece125ec79f95178e1af4da2a8b982de71ed42c31cac4b1d2f665355df5a/64");

            Assert.That(url, Is.EqualTo("http://crafatar:3000/renders/head/e019ece125ec79f95178e1af4da2a8b982de71ed42c31cac4b1d2f665355df5a?overlay"));
        }

        [Test]
        public void BuildMirrorHeadUrl_UsedAsRenderFallback()
        {
            var url = PreviewService.BuildMirrorHeadUrl(SkycryptBase, "abc123");

            Assert.That(url, Is.EqualTo("https://static.coflnet.com/sky/skycrypt/api/head/abc123"));
        }

        [Test]
        public void ExtractHeadHashFromRenderUrl_RoundTripsWithBuildHeadRenderUrl()
        {
            var renderUrl = PreviewService.BuildHeadRenderUrl(HeadRenderBase, "abc123");

            var hash = PreviewService.ExtractHeadHashFromRenderUrl(renderUrl);

            Assert.That(hash, Is.EqualTo("abc123"));
        }

        [Test]
        public void ShouldResolveViaHypixelApi_NullIcon_ResolvesViaApi()
        {
            Assert.That(PreviewService.ShouldResolveViaHypixelApi(null, isPet: false), Is.True);
        }

        [Test]
        public void ShouldResolveViaHypixelApi_OwnIconNonVanilla_ResolvesViaApi()
        {
            // regression: previously the own-icon check only triggered `isVanilla && isOwnIcon`,
            // so a non-vanilla request (isVanilla=false) whose IconUrl was our own circular
            // /static/icon/ url never got resolved via the Hypixel API and instead returned the
            // "image unobtainable (loop)" preview with no image - e.g. skull items whose
            // /api/item/{tag} was never present in the skycrypt mirror (heads are only mirrored by
            // texture hash, not tag).
            var isOwnIcon = PreviewService.ShouldResolveViaHypixelApi(
                "https://sky.coflnet.com/static/icon/SOME_SKULL_TAG", isPet: false);

            Assert.That(isOwnIcon, Is.True);
        }

        [Test]
        public void ShouldResolveViaHypixelApi_ExternalIcon_DoesNotResolveViaApi()
        {
            Assert.That(PreviewService.ShouldResolveViaHypixelApi(
                "https://static.coflnet.com/sky/skycrypt/api/item/OAK_LOG", isPet: false), Is.False);
        }

        [Test]
        public void ShouldResolveViaHypixelApi_Pet_NeverResolvesViaApi()
        {
            Assert.That(PreviewService.ShouldResolveViaHypixelApi(
                "https://sky.coflnet.com/static/icon/PET_SKIN_TAG", isPet: true), Is.False);
        }

        // regression: IconCanaryFailing{source="vanilla"} - the Items API returned
        // "https://static.coflnet.com/skyblock/item/4-0.png" as COBBLESTONE's IconUrl, a host that is
        // now entirely dead (every url under it 404s, verified live for 4-0, 1-0, 264-0, 351-0, 351-4).
        // Previously ShouldResolveViaHypixelApi trusted that url as-is, so the canary fetched a 404 and
        // reported vanilla=0. It must be treated the same as a missing icon.
        [Test]
        public void ShouldResolveViaHypixelApi_DeadStaticSkyblockItemUrl_ResolvesViaApi()
        {
            Assert.That(PreviewService.ShouldResolveViaHypixelApi(
                "https://static.coflnet.com/skyblock/item/4-0.png", isPet: false), Is.True);
        }

        [Test]
        public void ShouldResolveViaHypixelApi_DeadStaticSkyblockItemUrl_Pet_DoesNotResolveViaApi()
        {
            Assert.That(PreviewService.ShouldResolveViaHypixelApi(
                "https://static.coflnet.com/skyblock/item/351-4.png", isPet: true), Is.False);
        }

        [TestCase("https://static.coflnet.com/skyblock/item/4-0.png", true)]
        [TestCase("https://static.coflnet.com/skyblock/item/351-4.png", true)]
        [TestCase("https://static.coflnet.com/sky/skycrypt/api/item/COBBLESTONE", false)]
        [TestCase("https://sky.coflnet.com/static/icon/COBBLESTONE", false)]
        [TestCase(null, false)]
        public void IsDeadStaticSkyblockItemUrl_DetectsDeadHost(string url, bool expected)
        {
            Assert.That(PreviewService.IsDeadStaticSkyblockItemUrl(url), Is.EqualTo(expected));
        }

        [Test]
        public void IsOwnIconUrl_MatchesOnlyOwnPrefix()
        {
            Assert.That(PreviewService.IsOwnIconUrl("https://sky.coflnet.com/static/icon/TAG"), Is.True);
            Assert.That(PreviewService.IsOwnIconUrl("https://static.coflnet.com/sky/skycrypt/api/item/TAG"), Is.False);
            Assert.That(PreviewService.IsOwnIconUrl(null), Is.False);
        }

        [Test]
        public void IsSkycryptMirrorUrl_MatchesConfiguredBaseAndOldHosts()
        {
            Assert.That(PreviewService.IsSkycryptMirrorUrl(SkycryptBase + "/api/item/OAK_LOG", SkycryptBase), Is.True);
            Assert.That(PreviewService.IsSkycryptMirrorUrl("https://sky.shiiyu.moe/api/item/OAK_LOG", SkycryptBase), Is.True);
            Assert.That(PreviewService.IsSkycryptMirrorUrl("https://skycrypt.coflnet.com/api/item/OAK_LOG", SkycryptBase), Is.True);
            Assert.That(PreviewService.IsSkycryptMirrorUrl("https://sky.coflnet.com/static/icon/OAK_LOG", SkycryptBase), Is.False);
        }

        [Test]
        public void BuildProxyPath_KeepsSourceQuery()
        {
            // unescaped, imgproxy would strip ?overlay and render the head without its hat layer
            var source = new System.Uri("http://crafatar:3000/renders/head/abc123?overlay");
            var path = PreviewService.BuildProxyPath(source, 64);
            Assert.That(path, Is.EqualTo("/a/rs:fill:64:64/plain/http%3A%2F%2Fcrafatar%3A3000%2Frenders%2Fhead%2Fabc123%3Foverlay"));

            // RestSharp must not double-encode the escaped source
            var built = new RestSharp.RestClient("http://imgproxy").BuildUri(new RestSharp.RestRequest(path));
            Assert.That(built.AbsoluteUri, Is.EqualTo("http://imgproxy" + path));
        }
    }
}
