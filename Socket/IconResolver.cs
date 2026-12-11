using System.Threading.Tasks;
using Coflnet.Sky.Commands.Services;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Coflnet.Sky.Commands
{
    /// <summary>
    /// Finds icons for given query
    /// </summary>
    public class IconResolver
    {
        public static IconResolver Instance { get; }

        static IconResolver()
        {
            Instance = new IconResolver();
        }

        /// <summary>
        /// Find and returns item icon
        /// </summary>
        /// <param name="context"></param>
        /// <param name="path"></param>
        /// <returns></returns>
        public async Task Resolve(RequestContext context, string path)
        {
            var parts = path.Split("/");
            var tag = parts.Last();
            var isVanilla = false;
            if(tag == "vanilla")
            {
                tag = parts.Reverse().Skip(1).First();
                isVanilla = true;
            }
            tag = Uri.UnescapeDataString(Uri.UnescapeDataString(tag));
            Console.WriteLine("Resolving icon for " + tag);
            var key = "img" + tag;
            if (DiHandler.GetService<ItemDetails>().GetItemIdForTag(tag, false) <= 0)
            {
                if (!DiHandler.GetService<ItemDetails>().TagLookup.ContainsKey("PET_SKIN_" + tag))
                {
                    context.SetStatusCode(404);
                    context.SetContentType("text/plain");
                    await context.WriteAsync("The requested item was not found, please file a bugreport");
                    return;
                }
                tag = "PET_SKIN_" + tag;
            }
            var previewService = DiHandler.ServiceProvider.GetRequiredService<PreviewService>();
            var preview = await GetPreviewWithFallback(previewService.GetItemPreview, tag, isVanilla);
            var missing = IsMissing(preview);
            if (missing)
            {
                // transparent 64x64 image
                preview.Image = "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAQAAAAAYLlVAAAAOUlEQVR42u3OIQEAAAACIP1/2hkWWEBzVgEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAYF3YDicAEE8VTiYAAAAAElFTkSuQmCC";
                preview.MimeType = "image/png";

                Console.WriteLine("No image found for " + tag);
                TrackingService.Instance.TrackPage("https://error" + path, "not found/" + tag, null, null);
            }
            context.SetContentType(preview.MimeType);
            var (cacheControl, redisTtl) = GetCachePolicy(preview, missing);
            context.AddHeader("cache-control", cacheControl);
            var save = CacheService.Instance.SaveInRedis(key, preview, redisTtl);
            await context.WriteAsync(Convert.FromBase64String(preview.Image));
            await save;
        }

        internal static (string CacheControl, TimeSpan RedisTtl) GetCachePolicy(PreviewService.Preview preview, bool missing)
        {
            if (preview.IsPaperFallback)
                return ($"public,max-age={PreviewService.Preview.PaperFallbackCacheSeconds}", TimeSpan.FromSeconds(PreviewService.Preview.PaperFallbackCacheSeconds));
            if (missing)
                return ("public,max-age=120", TimeSpan.FromSeconds(1));
            return ("public,max-age=31536000", TimeSpan.FromDays(0.1));
        }

        /// <summary>
        /// Loads the preview, falling back to the non-vanilla icon if the vanilla one can't be loaded
        /// </summary>
        public static async Task<PreviewService.Preview> GetPreviewWithFallback(Func<string, bool, int, Task<PreviewService.Preview>> load, string tag, bool isVanilla)
        {
            if (!isVanilla)
                return await load(tag, false, 64);
            PreviewService.Preview preview = null;
            try
            {
                preview = await load(tag, true, 64);
            }
            catch (Exception e)
            {
                Console.WriteLine($"Failed to load vanilla icon for {tag}, falling back to non-vanilla {e.Message}");
            }
            if (!IsMissing(preview))
                return preview;
            return await load(tag, false, 64);
        }

        /// <summary>
        /// Whether the preview contains no usable image
        /// </summary>
        public static bool IsMissing(PreviewService.Preview preview)
        {
            return preview?.Image == null || preview.Image == "cmVxdWVzdGVkIFVSTCBpcyBub3QgYWxsb3dlZAo=" || preview.Image.Length < 50;
        }
    }
}
