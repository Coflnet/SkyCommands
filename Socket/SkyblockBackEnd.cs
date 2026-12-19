using System.Collections.Concurrent;
using System.Diagnostics;
using MessagePack;
using WebSocketSharp;
using WebSocketSharp.Server;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RateLimiter;
using ComposableAsync;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.MC;
using System.Threading;

namespace Coflnet.Sky.Commands
{
    public class SkyblockBackEnd : WebSocketBehavior, IFlipConnection, IPlayerInfo, ILiveUpdateConnection
    {
        public static Dictionary<string, Command> Commands = new Dictionary<string, Command>();
        internal static ConcurrentDictionary<long, SkyblockBackEnd> Subscribers = new ConcurrentDictionary<long, SkyblockBackEnd>();
        public static int ConnectionCount => Subscribers.Count;
        // readonly access to subscribers
        public static IEnumerable<SkyblockBackEnd> SubscribersReadOnly => Subscribers.Values;

        public long Id { get; set; }
        public int SubFlipMsgId;

        private static Prometheus.Counter FlipSendCount = Prometheus.Metrics.CreateCounter("sky_commands_flip_send", "How many flips were sent ");
        private static Prometheus.Gauge OpenSessions = Prometheus.Metrics.CreateGauge("sky_commands_connections", "How many connections are open");

        private int _userId;
        /// <summary>
        /// if user logged in this is set to his id. throws an exception otherwise
        /// </summary>
        public int UserId
        {
            get
            {
                if (_userId == 0)
                    throw new CoflnetException("user_not_set", "please login first before executing this");
                return _userId;
            }
            set
            {
                // the identity of a socket never changes once set, everything in flight (tier lookups, settings writes,
                // flips matched against the settings) keeps belonging to the same account
                var previous = Interlocked.CompareExchange(ref _userId, value, 0);
                if (previous == 0 || previous == value)
                    return;
                RejectUserChange();
            }
        }

        /// <summary>
        /// A login as another account on a live socket: keep the identity, drop the connection so the client reconnects and logs in fresh.
        /// </summary>
        private void RejectUserChange()
        {
            CloseForUserChange();
            throw new CoflnetException("user_changed", "This connection belongs to another account, reconnect to login again");
        }

        /// <summary>
        /// Closes the websocket, the normal close handling (<see cref="OnClose"/>) then removes the connection from the flipper sets
        /// and disposes its subscriptions. The close frame carries the reason. Commands run on the thread pool (<see cref="ExecuteCommand"/>),
        /// never on the receive thread, so the synchronous close (it waits for the close handshake) is safe here.
        /// CloseAsync is not an option, it uses Action.BeginInvoke which throws on .NET Core.
        /// </summary>
        internal virtual void CloseForUserChange()
        {
            try
            {
                Close(CloseStatusCode.PolicyViolation, "user_changed");
            }
            catch (Exception e)
            {
                // session not started or already gone, must never pre-empt the user_changed exception
                dev.Logger.Instance.Error(e, "closing connection after user change");
            }
        }

        string IFlipConnection.UserId => UserId.ToString();
        string IFlipConnection.GameServer => "skyblock";

        public FlipSettings Settings => FlipSettings?.Value ?? OldFallbackSettings;

        public FlipSettings OldFallbackSettings;


        public SelfUpdatingValue<FlipSettings> FlipSettings;
        public string ClientIp => this.Headers["X-Real-Ip"];
        public SelfUpdatingValue<AccountInfo> AccountInfo;
        private TimeSpan flipDelay = TimeSpan.FromSeconds(2);

        public event Action<SkyblockBackEnd> OnBeforeClose;

        void ILiveUpdateConnection.RegisterCloseHandler(Action onClose)
        {
            OnBeforeClose += _ => onClose();
            // commands run on the thread pool and can finish after CleanupConnection already fired OnBeforeClose;
            // run the handler right away then (handlers are idempotent, a concurrent cleanup may run it twice)
            if (Volatile.Read(ref cleanedUp) == 1)
                onClose();
        }

        /// <summary>
        /// The last or default settings change captured for this user/connection
        /// </summary>
        /// <returns></returns>
        public SettingsChange LatestSettings { get; set; } = new SettingsChange();

        AccountInfo IFlipConnection.AccountInfo => AccountInfo;

        public long Purse { get => -1; set => throw new NotImplementedException(); }
        public long AhSlotsOpen { get => -1; set => throw new NotImplementedException(); }
        public AccountTier SessionTier { get; set; }
        /// <summary>
        /// Whether the last flip subscribe of this socket succeeded (set by the subscribe commands).
        /// The tier refresh must not promote a connection whose subscription failed.
        /// </summary>
        public bool HasFlipSubscription
        {
            get => hasFlipSubscription;
            set
            {
                hasFlipSubscription = value;
                Interlocked.Increment(ref subscriptionGeneration);
            }
        }
        private volatile bool hasFlipSubscription;
        /// <summary>Changes on every (re-)subscribe so a tier refresh that started before it can tell its result is stale</summary>
        private int subscriptionGeneration;

        internal static readonly UserTierCache TierCache = new UserTierCache();

        /// <summary>
        /// Tier the periodic refresh of <see cref="FlipConWrapper"/> should place this connection in.
        /// Uses the same source as the flip subscribe command (<see cref="PremiumService.GetCurrentTier"/>, shared
        /// per user via <see cref="UserTierCache"/>) so expired premium gets downgraded and newly bought premium
        /// upgraded. Never throws and persists nothing; anonymous or not subscribed connections are NONE.
        /// </summary>
        public Task<AccountTier> UserAccountTier()
        {
            return ResolveAccountTier(userId => Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<PremiumService>(DiHandler.ServiceProvider).GetCurrentTier(userId));
        }

        /// <summary>
        /// The tier the subscribe command puts a user of the given tier in, FlipperService places SUPER_PREMIUM in the top set.
        /// </summary>
        internal static AccountTier SubscribePathTier(AccountTier tier)
        {
            return tier switch
            {
                AccountTier.STARTER_PREMIUM or AccountTier.PREMIUM or AccountTier.PREMIUM_PLUS or AccountTier.SUPER_PREMIUM => tier,
                _ => AccountTier.NONE
            };
        }

        internal async Task<AccountTier> ResolveAccountTier(Func<string, Task<(AccountTier?, DateTime)>> lookup, UserTierCache cache = null)
        {
            cache ??= TierCache;
            var userId = _userId;
            try
            {
                // the user can change on a live socket (login without resubscribe), only trust a result for the current user
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    userId = _userId;
                    var generation = Volatile.Read(ref subscriptionGeneration);
                    if (userId == 0 || !HasFlipSubscription)
                        return AccountTier.NONE;
                    var current = await cache.Get(userId, lookup).ConfigureAwait(false);
                    // a re-subscribe during the lookup already assigned a newer tier, look again (the subscribe lookup fed the cache)
                    if (userId != _userId || generation != Volatile.Read(ref subscriptionGeneration))
                        continue;
                    if (current.Item1 == null)
                        return KnownTierOnFailure(cache, userId);
                    await SyncAccountInfo(userId, current).ConfigureAwait(false);
                    if (userId != _userId || generation != Volatile.Read(ref subscriptionGeneration))
                        continue;
                    SessionTier = current.Item1.Value;
                    return SubscribePathTier(current.Item1.Value);
                }
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "refreshing account tier");
                return KnownTierOnFailure(cache, userId);
            }
            return AccountTier.NONE;
        }

        /// <summary>
        /// A failed lookup keeps the known tier, but only while the last successful lookup (plus a grace period)
        /// says the premium can still be valid
        /// </summary>
        private AccountTier KnownTierOnFailure(UserTierCache cache, int userId)
        {
            if (userId == 0 || userId != _userId || !cache.TryGetKnownTier(userId, out var known))
                return AccountTier.NONE;
            return SubscribePathTier(known);
        }

        /// <summary>
        /// Brings the stored account info in step with a refreshed tier (like the mod connection does), the flip workers
        /// size themselves from AccountInfo.Tier. Never fails the refresh.
        /// </summary>
        private async Task SyncAccountInfo(int userId, (AccountTier?, DateTime) current)
        {
            try
            {
                // capture once, the write goes to the object checked here
                var holder = AccountInfo;
                var info = holder?.Value;
                // only an account info owned by the user the tier was fetched for
                if (info == null || info.UserId != userId.ToString())
                    return;
                // same condition as the mod's AccountTierManager: free tiers get a new expiry on every lookup, that is no change
                if (info.Tier == current.Item1 && (current.Item1 == AccountTier.NONE || info.ExpiresAt == current.Item2))
                    return;
                info.Tier = current.Item1.Value;
                info.ExpiresAt = current.Item2;
                await holder.Update().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "syncing account info tier");
            }
        }

        /// <summary>
        /// Loads the account info of the user. Its owner is always set, infos stored by older versions lack it
        /// (they were loaded by the user's own key, so they are theirs).
        /// </summary>
        public static async Task<SelfUpdatingValue<AccountInfo>> LoadAccountInfo(int userId)
        {
            var loaded = await SelfUpdatingValue<AccountInfo>.Create(userId.ToString(), "accountInfo", () => new AccountInfo() { UserId = userId.ToString() });
            if (loaded.Value != null && string.IsNullOrEmpty(loaded.Value.UserId))
                loaded.Value.UserId = userId.ToString();
            return loaded;
        }

        /// <summary>
        /// Looks up the tier for the subscribe commands. Always asks the premium api and feeds the shared cache
        /// so a following refresh can't downgrade with an older cached value.
        /// </summary>
        public static Task<(AccountTier?, DateTime)> FetchCurrentTier(int userId)
        {
            return TierCache.Fetch(userId, id => Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<PremiumService>(DiHandler.ServiceProvider).GetCurrentTier(id));
        }

        public string McName { get => null; set => throw new NotImplementedException(); }
        public string McUuid { get => null; set => throw new NotImplementedException(); }

        private TimeLimiter limiter;
        public static event Action NextUpdateStart;
        private static Timer updateTimer;
        private ConcurrentDictionary<long, DateTime> SentFlips = new ConcurrentDictionary<long, DateTime>();

        static SkyblockBackEnd()
        {
            Commands.Add("search", new SearchCommand());
            Commands.Add("itemPrices", new ItemPricesCommand());
            Commands.Add("playerDetails", new PlayerDetailsCommand());
            Commands.Add("version", new GetVersionCommand());
            Commands.Add("auctionDetails", new AuctionDetails());
            Commands.Add("itemDetails", new ItemDetailsCommand());
            Commands.Add("playerAuctions", new PlayerAuctionsCommand());
            Commands.Add("playerBids", new PlayerBidsCommand());
            Commands.Add("allItemNames", new AllItemNamesCommand());
            Commands.Add("getAllEnchantments", new GetAllEnchantmentsCommand());
            Commands.Add("getEnchantments", new GetEnchantmentsCommand());
            Commands.Add("fullSearch", new FullSearchCommand());
            Commands.Add("itemSearch", new ItemSearchCommand());
            Commands.Add("pPrev", new PlayerPreviewCommand());
            Commands.Add("iPrev", new ItemPreviewCommand());
            Commands.Add("trackSearch", new TrackSearchCommand());
            Commands.Add("playerName", new PlayerNameCommand());
            //Commands.Add("subscribe", new SubscribeCommand());
            //Commands.Add("unsubscribe", new UnsubscribeCommand());
            Commands.Add("pricerdicer", new PricerDicerCommand());
            Commands.Add("recentAuctions", new GetRecentAuctionsCommand());
            Commands.Add("activeAuctions", new GetActiveAuctionsCommand());
            Commands.Add("premiumExpiration", new PremiumExpirationCommand());
            Commands.Add("setConId", new SetConnectionIdCommand());
            Commands.Add("getRefInfo", new GetRefInfoCommand());
            Commands.Add("setRef", new SetMyReferalCommand());
            Commands.Add("conMc", new ConnectMCAccountCommand());


            Commands.Add("subscribe", new PushSubscribeCommand());
            Commands.Add("unsubscribe", new DeleteSubscriptionCommand());
            Commands.Add("unsubscribeAll", new DeleteAllSubscriptionsCommand());
            Commands.Add("subscriptions", new GetSubscriptionsCommand());
            Commands.Add("token", new RegisterPushTokenCommand());
            Commands.Add("addDevice", new RegisterPushTokenCommand());
            Commands.Add("getDevices", new GetDeviceListCommand());
            Commands.Add("deleteDevice", new DeleteDeviceCommand());
            Commands.Add("testNotification", new SendTestNotificationCommand());
            Commands.Add("subEvents", new SubEventsCommand());

            // live websocket updates: one topic per connection, replaced on each subscribe, optionally stopped by unsubUpdates
            Commands.Add("subUpdates", new SubscribeUpdatesCommand());
            Commands.Add("unsubUpdates", new UnsubscribeUpdatesCommand());


            Commands.Add("setGoogle", new SetGoogleIdCommand());
            Commands.Add("accountInfo", new AccountInfoCommand());
            Commands.Add("loginWithToken", new LoginWithToken());


            Commands.Add("getCoflOwned", new GetCoflOwnerShipCommand());
            Commands.Add("getCoflBalance", new GetCoflBalanceCommand());
            Commands.Add("transferCofl", new TransferCoinsCommand());
            Commands.Add("getProducts", new GetProductsCommand());
            Commands.Add("getPrices", new GetPricesCommand());

            Commands.Add("getFilter", new GetFilterOptionsCommand());
            Commands.Add("filterFor", new GetFilterForCommand());
            Commands.Add("flipFilters", new GetFlipFiltersCommand());
            Commands.Add("publishedConfigs", new GetPublishedConfigsCommand());
            Commands.Add("updateConfig", new UpdateConfigCommand());
            Commands.Add("loadConfig", new LoadConfigCommand());

            Commands.Add("subFlip", new SubFlipperCommand());
            Commands.Add("subFlipAnonym", new SubFlipAnonymousCommand());
            Commands.Add("unsubFlip", new UnsubFlipperCommand());
            Commands.Add("getFlips", new RecentFlipsCommand());
            Commands.Add("flipBased", new BasedOnCommand());
            Commands.Add("authCon", new AuthorizeConnectionCommand());
            Commands.Add("setFlipSetting", new FlipSettingsSetCommand());

            // sync commands
            Commands.Add("playerSync", new PlayerSyncCommand());
            Commands.Add("itemSync", new ItemSyncCommand());
            Commands.Add("pricesSync", new PricesSyncCommand());


            Commands.Add("newPlayers", new NewPlayersCommand());
            Commands.Add("newItems", new NewItemsCommand());
            Commands.Add("popularSearches", new PopularSearchesCommand());
            Commands.Add("endedAuctions", new EndedAuctionsCommand());
            Commands.Add("newAuctions", new NewAuctionsCommand());
            Commands.Add("p", new PingCommand());

            Commands.Add("getFlipSettings", new GetFlipSettingsCommand());
            UpdateTimerPing();
        }

        private static void UpdateTimerPing()
        {
            Task.Run(async () =>
            {
                var nextUpdate = await new NextUpdateRetriever().Get();
                var next = nextUpdate - TimeSpan.FromSeconds(10);
                if (updateTimer == null)
                {
                    updateTimer = new Timer((e) =>
                        {
                            try
                            {
                                NextUpdateStart?.Invoke();
                                if (DateTime.Now.Minute % 10 == 0)
                                    UpdateTimerPing();
                            }
                            catch (Exception ex)
                            {
                                dev.Logger.Instance.Error(ex, "sending next update");
                            }
                        }, null, next - DateTime.Now, TimeSpan.FromMinutes(1));
                }
                updateTimer.Change(next - DateTime.Now, TimeSpan.FromSeconds(59));
            });
        }

        public SkyblockBackEnd()
        {
            limiter = TimeLimiter.GetFromMaxCountByInterval(5, TimeSpan.FromSeconds(2));
        }

        int waiting = 0;

        protected override void OnMessage(MessageEventArgs e)
        {
            long mId = 0;
            try
            {
                SocketMessageData data;

                if (e.IsText)
                {
                    string body = e.Data;
                    data = ParseData(body);
                }
                else
                    data = MessagePackSerializer.Deserialize<SocketMessageData>(e.RawData);

                mId = data.mId;
                data.Connection = this;

                if (!Commands.ContainsKey(data.Type))
                {
                    data.SendBack(new MessageData("error", $"The command `{data.Type}` is Unkown, please check your spelling"));
                    return;
                }

                var limit = 20;
                if (_userId == 0) // not logged in
                    limit = 5;

                if (waiting > limit)
                {
                    dev.Logger.Instance.Error($"triggered rate limit {data.Type} {data.Connection?.Id}");
                    SendBack(new MessageData("error", JsonConvert.SerializeObject(new { Slug = "stop_it", Message = "Your connection is sending to many requests. Please slow down." })) { mId = mId });
                    return;
                }

                ExecuteCommand(data);
            }
            catch (CoflnetException ex)
            {

                SendBack(new MessageData("error", JsonConvert.SerializeObject(new { ex.Slug, ex.Message })) { mId = mId });
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.StackTrace);
                SendBack(new MessageData("error", "The Message has to follow the format {\"type\":\"SomeType\",\"data\":\"\"}") { mId = mId });

                throw new Exception("unkown error onmessage from websocket", ex);
            }
        }

        private void ExecuteCommand(SocketMessageData data)
        {
            Task.Run(async () =>
            {
                Interlocked.Increment(ref waiting);
                await limiter;
                Interlocked.Decrement(ref waiting);
                string traceId = "";
                var source = DiHandler.GetService<ActivitySource>();
                try
                {
                    if (Server.IsPublicCommand(data.Type) && Commands[data.Type].Cacheable
                        && (await CacheService.Instance.TryFromCacheAsync(data)).IsFlagSet(CacheStatus.VALID))
                        return;

                    using var span = source.StartActivity(data.Type)
                        ?.AddTag("type", "websocket")
                        .AddTag("body", data.Data.Truncate(20))
                        .AddTag("server", System.Net.Dns.GetHostName());
                    data.Span = span;
                    try
                    {
                        await Commands[data.Type].Execute(data);
                    }
                    catch (Payments.Client.Client.ApiException pe)
                    {
                        data.LogError(pe, "executing command");
                        span?.AddTag("extraData", JsonConvert.SerializeObject(pe.ErrorContent));
                        span?.AddTag("statusCode", pe.ErrorCode);
                        traceId = span?.TraceId.ToString();
                        throw;
                    }
                    catch (Exception e)
                    {
                        data.LogError(e, "executing command");
                        traceId = span?.TraceId.ToString();
                        throw;
                    }
                }
                catch (CoflnetException ex)
                {
                    await SendCoflnetException(data, ex);
                }
                catch (Exception ex)
                {
                    var cofl = ex.InnerException as CoflnetException;
                    if (cofl != null)
                    {
                        // wrapped exception (eg. Theaded)
                        await SendCoflnetException(data, cofl);
                        return;
                    }
                    using var span = source.StartActivity("error")?.AddTag("type", data.Type);
                    span?.AddTag("message", ex.Message);
                    span?.AddTag("stacktrace", ex.StackTrace);
                    span?.AddTag("id", traceId);
                    span?.AddTag("userId", data.Connection._userId);
                    dev.Logger.Instance.Error($"Fatal error on Command {JsonConvert.SerializeObject(data)} {ex.Message} {ex.StackTrace} \n{ex.InnerException?.Message} {ex.InnerException?.StackTrace} {traceId}");
                    await data.SendBack(new MessageData("error", JsonConvert.SerializeObject(new
                    {
                        slug = "unknown",
                        message = "An unexpected error occured, please report this with the trace id " + traceId,
                        traceId = traceId
                    }))
                    { mId = data.mId });
                }
                await Task.Delay(100); // take a break (cpu wise)
            }, new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token).ConfigureAwait(false);
        }

        private static Task SendCoflnetException(SocketMessageData data, CoflnetException ex)
        {
            return data.SendBack(new MessageData("error", JsonConvert.SerializeObject(new { slug = ex.Slug, message = ex.Message })) { mId = data.mId });
        }

        private static SocketMessageData ParseData(string body)
        {
            try
            {
                var data = MessagePackSerializer.Deserialize<SocketMessageData>(MessagePackSerializer.ConvertFromJson(body));
                if (data.Data != null)
                    data.Data = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(data.Data));
                return data;
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "parsing data");
                throw;
            }

        }




        protected override void OnError(ErrorEventArgs e)
        {
            base.OnError(e);
            Console.WriteLine("=============================\nclosed socket because error");
            Console.WriteLine(e.Message);
            Console.WriteLine(e.Exception?.Message);
            CleanupConnection();
            // Errors (eg. a failed send) never close the library session by themselves, only
            // ever raise OnError. Without this the session stays "Open" in the library's session
            // manager forever, even though our app-level state was already torn down above.
            // Abnormal (1006) is a reserved code that is never written to the wire, so this is a
            // safe local-only close for a connection that may already be dead - it mirrors what
            // WebSocketSessionManager.Sweep uses when it reaps stale sessions.
            Close(CloseStatusCode.Abnormal, string.Empty);
        }

        protected override void OnClose(CloseEventArgs e)
        {
            base.OnClose(e);
            Console.WriteLine(e.Reason);
            CleanupConnection();
            OpenSessions.Set(Sessions.Count);
        }

        private int cleanedUp;

        /// <summary>
        /// Tears down all app-level state tied to this connection (subscriptions, flip settings,
        /// account info, timers, flipper registration). Idempotent so it can safely be called from
        /// both OnError and OnClose, whichever fires first (or, when OnError forces the library
        /// session closed, both, since that triggers a re-entrant OnClose).
        /// </summary>
        internal void CleanupConnection()
        {
            if (Interlocked.Exchange(ref cleanedUp, 1) == 1)
                return; // already cleaned up
            OnBeforeClose?.Invoke(this);
            Subscribers.TryRemove(Id, out SkyblockBackEnd value);
            FlipSettings?.Dispose();
            AccountInfo?.Dispose();
            SentFlips.Clear();
            NextUpdateStart -= SendNextUpdate;
            DiHandler.GetService<FlipperService>().RemoveConnection(this);
        }

        private void SendNextUpdate()
        {
            TrySendData(new MessageData("nextUpdate", ""));
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                this.TrySendData(new MessageData("ping", null));
                await UpdateFlipDelay();
            }, new CancellationTokenSource(TimeSpan.FromMinutes(1)).Token);
        }

        /// <summary>
        /// Ask the flip tracker service for an flip delay estimate
        /// Uses a simplified calculation compared to the mod just to stop people from using the website socket instead.
        /// </summary>
        /// <returns></returns>
        private async Task UpdateFlipDelay()
        {
            if (AccountInfo?.Value?.McIds == null || AccountInfo.Value.McIds.Count == 0)
                return; // leave delay at default of 2 if no account verified
            try
            {
                var breakdown = await DiHandler.GetService<FlipTrackingService>().GetSpeedComp(AccountInfo.Value.McIds);
                var hourCount = breakdown?.Times?.Where(t => t.TotalSeconds > 1).GroupBy(t => System.TimeSpan.Parse(t.Age).Hours).Count() ?? 0;
                flipDelay = TimeSpan.FromSeconds((breakdown?.Penalty ?? 2) + Math.Min(hourCount, 5));
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "trying to update delay");
            }
        }

        protected override void OnOpen()
        {
            base.OnOpen();
            SetConnectionId(this.ID);
            NextUpdateStart += SendNextUpdate;
            OpenSessions.Set(Sessions.Count);
        }

        public void SetConnectionId(string stringId)
        {
            IncreaseRateLimit();
            long id = GetSessionId(stringId);
            long oldId = this.Id;
            this.Id = id;
            if (id == 0)
                return;

            if (Subscribers.TryRemove(id, out SkyblockBackEnd value))
            {
                // there was an old session, clean up
                // Todo (currently nothing to clean)
            }
            // remove previously set id
            Subscribers.TryRemove(oldId, out value);

            Subscribers.AddOrUpdate(id, this, (key, old) => this);
        }

        /// <summary>
        /// Increases the connection rate limit, after wating for the ip rate limit
        /// </summary>
        private void IncreaseRateLimit()
        {
            Task.Run(async () =>
            {
                await IpRateLimiter.Instance.WaitUntilAllowed(ClientIp);

                var constraint2 = new CountByIntervalAwaitableConstraint(10, TimeSpan.FromSeconds(2));
                var heavyUsage = new CountByIntervalAwaitableConstraint(40, TimeSpan.FromSeconds(20));

                limiter = TimeLimiter.Compose(constraint2, heavyUsage);
            }).ConfigureAwait(false);
        }

        private long GetSessionId(string stringId)
        {
            stringId = stringId ?? this.QueryString["id"];

            long id = 0;
            if (stringId != null && stringId.Length > 4)
                id = ((long)stringId.Substring(0, stringId.Length / 2).GetHashCode()) << 32 + stringId.Substring(stringId.Length / 2, stringId.Length / 2).GetHashCode();
            return id;
        }
        public static bool SendTo(MessageData data, long connectionId)
        {
            var connected = Subscribers.TryGetValue(connectionId, out SkyblockBackEnd value);
            if (connected)
                value.SendBack(data);

            return connected;
        }

        public void SendBack(MessageData data)
        {
            // Send throws unless Open, a closing socket (eg. after user_changed) can't take the reply of the failed command
            if (this.ReadyState != WebSocketState.Open)
                return;
            Send(MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(data)));
        }

        public async Task<bool> SendFlip(FlipInstance flip)
        {
            try
            {
                if (Settings == null || !Settings.MatchesSettings(flip).Item1)
                    return true;
            }
            catch (CoflnetException e)
            {
                if (e.Slug == "filter_unknown")
                {
                    RemoveFiltersWithError(flip, Settings.BlackList);
                    RemoveFiltersWithError(flip, Settings.WhiteList);
                }
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "error while settings matching flip");
                return true;
            }
            if (!SentFlips.TryAdd(flip.UId, DateTime.Now))
            {
                foreach (var item in SentFlips.Keys.ToList())
                {
                    if (SentFlips.TryGetValue(item, out DateTime time) && time + TimeSpan.FromMinutes(3) < DateTime.Now)
                        SentFlips.TryRemove(item, out _);
                }
                return true;
            }
            await FlipperService.FillVisibilityProbs(flip, this.Settings);
            if (!Settings.MatchesSettings(flip).Item1)
                return true; // test again after filling visibility probs
            if(flip.Auction.Context?.ContainsKey("pre-api") ?? false)
            {
                // pre api flip, add extra delay
                flipDelay += TimeSpan.FromSeconds(10);
            }
            var data = new MessageData("flip", JSON.Stringify(flip));

            await TrackFlipReceive(flip);
            if (flipDelay > TimeSpan.FromSeconds(0))
                await Task.Delay(flipDelay); // make sure nobody skips mod delay with website socket
            FlipSendCount.Inc();
            return TrySendData(data);
        }

        private void RemoveFiltersWithError(FlipInstance testFlip, List<ListEntry> blacklist, bool whiteList = false)
        {
            foreach (var item in blacklist.ToList())
            {
                try
                {
                    var expression = item.GetExpression(null);
                    expression.Compile()(testFlip);
                }
                catch (Exception)
                {
                    blacklist.Remove(item);
                    dev.Logger.Instance.Error($"Removed unknown filter {JsonConvert.SerializeObject(item)} for {UserId}");
                }
            }
        }

        /// <summary>
        /// Tracks flip receive to estimate buy time (and prevent macroing)
        /// </summary>
        /// <param name="flip"></param>
        /// <returns></returns>
        private async Task TrackFlipReceive(FlipInstance flip)
        {
            var flippingAs = AccountInfo?.Value?.McIds?.LastOrDefault();
            if (flippingAs != null)
                // this is actually syncronous
                await DiHandler.GetService<FlipTrackingService>()
                    .ReceiveFlip(flip.Uuid, flippingAs, DateTime.Now);
        }

        private bool TrySendData(MessageData data)
        {
            if (this.ReadyState != WebSocketState.Open)
                return false;
            data.mId = SubFlipMsgId;
            try
            {
                SendBack(data);
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "could not send back");
                return false;
            }
            return true;
        }

        public Task<bool> SendSold(string uuid)
        {
            if (!SentFlips.ContainsKey(AuctionService.Instance.GetId(uuid)))
                return Task.FromResult(true);
            return Task.FromResult(TrySendData(new MessageData("sold", uuid)));
        }

        public Task<bool> SendFlip(LowPricedAuction flip)
        {
            return SendFlip(FlipperService.LowPriceToFlip(flip));
        }

        void IFlipConnection.Log(string message, Microsoft.Extensions.Logging.LogLevel level)
        {
            // has no log target
            if (_userId != 0 && UserId < 10)
                Console.WriteLine(level + ": " + message);
        }

        public async Task SendBatch(IEnumerable<LowPricedAuction> flips)
        {
            if (this.ReadyState == WebSocketState.Closed)
            {
                DiHandler.GetService<FlipperService>().RemoveConnection(this);
                return;
            }
            foreach (var flip in flips)
            {
                await SendFlip(flip);
            }
        }
    }
}