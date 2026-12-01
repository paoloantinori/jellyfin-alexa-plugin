using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Apl;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler.Intent;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using Microsoft.Extensions.DependencyInjection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// Routing-level coverage tests (JF-433). Prove that the dispatch layer (CanHandle +
/// registration order + force-route) behaves as expected and catches the failure classes
/// invisible to direct HandleAsync tests (dead handler code, dispatch-order drift,
/// force-route bugs).
/// </summary>
[Collection("Plugin")]
public class DispatchRoutingTests : PluginTestBase
{

    [Fact]
    public void Handlers_Registered_FallbackLast_OthersAlphabetical()
    {
        // Pins the ordering semantics the controller relies on (first CanHandle match
        // in registration order wins): FallbackIntentHandler last, everything else
        // alphabetical by type name.
        var handlerTypes = DispatchHarness.RegisteredHandlerTypes();

        Assert.Same(typeof(FallbackIntentHandler), handlerTypes[^1]);

        var nonFallback = handlerTypes.Take(handlerTypes.Count - 1).ToList();
        Assert.Equal(
            nonFallback.OrderBy(t => t.Name).ToList(),
            nonFallback);
    }

    private static ServiceCollection RunRegistrator()
    {
        var services = new ServiceCollection();
        new Jellyfin.Plugin.AlexaSkill.EntryPoints.Registrator()
            .RegisterServices(services, Mock.Of<MediaBrowser.Controller.IServerApplicationHost>());
        return services;
    }

    [Fact]
    public void RealRegistrator_RegistersHandlers_InHarnessOrder()
    {
        // The strongest mirror check: run the REAL Registrator against a real DI
        // service collection and compare the BaseHandler registration descriptors to
        // the harness's order. Without this, a Registrator edit (filter, ordering,
        // service type) would drift production dispatch while the harness stays green,
        // which is exactly the incident class this harness exists to catch.
        var services = RunRegistrator();

        List<Type> registeredByRegistrator = services
            .Where(d => d.ServiceType == typeof(BaseHandler) && d.ImplementationType != null)
            .Select(d => d.ImplementationType!)
            .ToList();

        Assert.Equal(
            DispatchHarness.RegisteredHandlerTypes(),
            registeredByRegistrator);
    }

    [Fact]
    public void RealRegistrator_RegistersGenreVocabularyCache_JF645()
    {
        // JF-645 item 3's production wiring guard: the genre handlers take the
        // vocabulary cache as an OPTIONAL ctor param, so a deleted registration
        // silently leaves every handler on cache=null (uncached refetch of the
        // ~500-row genre vocabulary on every kana genre request, the exact cost
        // the item was filed to remove) while the whole suite stays green (handler
        // tests construct the cache directly or not at all; DispatchHarness
        // fabricates its own). This pin fails on the deleted or retyped
        // registration (the RealRegistrator mirror shape above).
        var services = RunRegistrator();

        Assert.Contains(services, d => d.ServiceType == typeof(Jellyfin.Plugin.AlexaSkill.Alexa.Cache.GenreVocabularyCache));
    }

    [Fact]
    public void RealRegistrator_RegistersPlaySongTypedSingleton_JF876()
    {
        // JF-876's production wiring guard, the JF-645 shape: the song-carrier
        // delegation target is an OPTIONAL ctor param on PlayVideoIntentHandler,
        // so a deleted registration silently degrades to the per-request
        // InvalidOperationException on the misroute shape while the whole suite
        // stays green (handler tests inject the target explicitly; the harness
        // fabricates its own). This pin fails on the deleted or retyped
        // registration. JF-882 made the same target a REQUIRED ctor dependency
        // of PlayBook/PlayEpisode/PlayAlbum, so the registration now guards four
        // dependents at once.
        var services = RunRegistrator();

        Assert.Contains(services, d => d.ServiceType == typeof(Jellyfin.Plugin.AlexaSkill.Alexa.Handler.PlaySongIntentHandler));
    }

    [Fact]
    public void RealRegistrator_RegistersGenreVocabularyIndex_JF997()
    {
        // JF-997's production wiring guard, the JF-645 shape once more: the genre
        // miss suggestion reads the background-warmed genre vocabulary index as
        // an OPTIONAL ctor param, so a deleted registration silently returns the
        // feature to its dead-for-non-kana-households state (plain Tell on every
        // genre miss) while the whole suite stays green (handler tests inject the
        // index explicitly or omit it; the harness fabricates its own). This pin
        // fails on the deleted or retyped index registration.
        var services = RunRegistrator();

        Assert.Contains(services, d => d.ServiceType == typeof(Jellyfin.Plugin.AlexaSkill.Alexa.IGenreVocabularyIndex));
        Assert.Contains(services, d => d.ServiceType == typeof(Jellyfin.Plugin.AlexaSkill.Alexa.GenreVocabularyIndexService));
    }

    // JF-876 through the full harness path (composition-level, code-review F5):
    // a misrouted song ask that arrives as PlayMovieIntent with the song
    // carrier bled into the movie slot fill must dispatch to the PlayVideo
    // handler and ANSWER as a song play (AudioPlayer, JF-871 cascade intact),
    // not as a movie launch.
    [Fact]
    public async Task SongCarrierMisroute_PlayMovieDispatch_PlaysSongNotMovie()
    {
        using var harness = new DispatchHarness();
        var song = new MediaBrowser.Controller.Entities.Audio.Audio { Name = "Sunny Dancer", Id = Guid.NewGuid() };
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie { Name = "Sunny Dancer", Id = Guid.NewGuid() };

        var libraryManager = new Mock<MediaBrowser.Controller.Library.ILibraryManager>();
        libraryManager
            .Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
                string.Equals(q.SearchTerm, "sunny dancer", StringComparison.OrdinalIgnoreCase)
                    ? (q.IncludeItemTypes.Contains(BaseItemKind.Audio)
                        ? new List<BaseItem> { song }
                        : new List<BaseItem> { movie })
                    : new List<BaseItem>());
        var userManager = new Mock<MediaBrowser.Controller.Library.IUserManager>();
        userManager
            .Setup(um => um.GetUserById(It.IsAny<Guid>()))
            .Returns(TestHelpers.CreateJellyfinUser());
        harness.OverrideDependency(libraryManager.Object);
        harness.OverrideDependency(userManager.Object);

        Entities.User user = harness.EnableExecution();

        var request = new IntentRequest
        {
            Intent = new Intent
            {
                Name = IntentNames.PlayMovie,
                Slots = new Dictionary<string, Slot>
                {
                    ["movie"] = TestHelpers.ResolvedSlot("il brano sunny dancer", "Sunny Dancer", slotName: "movie")
                }
            },
            Locale = "en-US",
            RequestId = "jf876-dispatch"
        };
        var skillRequest = DispatchHarness.CreateSkillRequest(request, context: DispatchHarness.CreateExecutionContext(user));

        RoutingDecision decision = await harness.DispatchAsync(skillRequest);

        Assert.IsType<PlayVideoIntentHandler>(decision.Handler);
        Assert.NotNull(decision.Response);
        Assert.NotEmpty(decision.Response.Response.Directives.OfType<global::Alexa.NET.Response.Directive.AudioPlayerPlayDirective>());
        Assert.Empty(decision.Response.Response.Directives.OfType<Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>());
    }

    // JF-882 through the full harness path (the JF-876 composition shape, one
    // representative of the three sibling slots): a misrouted song ask that
    // arrives as PlayBookIntent with the song carrier bled into the book slot
    // fill must dispatch to the PlayBook handler and ANSWER as a song play
    // (AudioPlayer, JF-871 cascade intact), never as a book resolution.
    [Fact]
    public async Task SongCarrierMisroute_PlayBookDispatch_PlaysSongNotBook()
    {
        using var harness = new DispatchHarness();
        var song = new MediaBrowser.Controller.Entities.Audio.Audio { Name = "Sunny Dancer", Id = Guid.NewGuid() };
        var book = new MediaBrowser.Controller.Entities.AudioBook { Name = "Sunny Dancer", Id = Guid.NewGuid() };

        var libraryManager = new Mock<MediaBrowser.Controller.Library.ILibraryManager>();
        libraryManager
            .Setup(lm => lm.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
                string.Equals(q.SearchTerm, "sunny dancer", StringComparison.OrdinalIgnoreCase)
                    ? (q.IncludeItemTypes.Contains(BaseItemKind.Audio)
                        ? new List<BaseItem> { song }
                        : new List<BaseItem> { book })
                    : new List<BaseItem>());
        var userManager = new Mock<MediaBrowser.Controller.Library.IUserManager>();
        userManager
            .Setup(um => um.GetUserById(It.IsAny<Guid>()))
            .Returns(TestHelpers.CreateJellyfinUser());
        harness.OverrideDependency(libraryManager.Object);
        harness.OverrideDependency(userManager.Object);

        Entities.User user = harness.EnableExecution();

        var request = new IntentRequest
        {
            Intent = new Intent
            {
                Name = IntentNames.PlayBook,
                Slots = new Dictionary<string, Slot>
                {
                    ["book"] = TestHelpers.ResolvedSlot("il brano sunny dancer", "Sunny Dancer", slotName: "book")
                }
            },
            Locale = "en-US",
            RequestId = "jf882-dispatch"
        };
        var skillRequest = DispatchHarness.CreateSkillRequest(request, context: DispatchHarness.CreateExecutionContext(user));

        RoutingDecision decision = await harness.DispatchAsync(skillRequest);

        Assert.IsType<PlayBookIntentHandler>(decision.Handler);
        Assert.NotNull(decision.Response);
        Assert.NotEmpty(decision.Response.Response.Directives.OfType<global::Alexa.NET.Response.Directive.AudioPlayerPlayDirective>());
    }

    [Fact]
    public void AllHandlers_ConstructViaDefaultFactory()
    {
        // Construction smoke: the default dependency factory must build every
        // registered handler WITHOUT OverrideDependency. A future handler with an
        // unresolvable concrete dependency fails here naming the handler and the
        // remedy (DispatchHarness throws with instructions). Handlers is the cached
        // types.Select(CreateHandler) list, so asserting against it directly would be
        // tautological; the claim under test is only "construction succeeds for all".
        using var harness = new DispatchHarness();
        Assert.NotEmpty(harness.Handlers);
    }

    [Fact]
    public void FindSongSessionKey_PinnedToWireFormatLiteral()
    {
        // Pins the constant AND the harness literal to the wire-format literal
        // "FindSongSessionData" (the key Alexa echoes back in session attributes; it
        // must never change). The production force-route reader (HandlerSelector, used
        // by the controller and this harness) matches on the constant, so both pins
        // plus the shared selection path make a rename impossible to miss.
        Assert.Equal("FindSongSessionData", FindSongIntentHandler.SessionDataKey);
        Assert.Equal("FindSongSessionData", DispatchHarness.FindSongSessionKey);
    }

    // Every intent name constant has exactly one claiming handler, and the harness
    // selects a claimer. IntentNames covers all custom intent constants plus the
    // AMAZON.* built-ins (except ProactiveSubscriptionChanged, a request type).
    [Fact]
    public void EveryNamedIntent_HasExactlyOneOwner_AndHarnessSelectsIt()
    {
        using var harness = new DispatchHarness();

        // No intent is currently multi-owned; a new entry here means two handlers'
        // CanHandle claim the same intent name and registration order silently picks.
        var multiOwnerAllowlist = new HashSet<string>(StringComparer.Ordinal);

        foreach (string intentName in EnumerateIntentNameConstants())
        {
            IntentRequest request = IntentProbe(intentName);
            List<BaseHandler> claimers = harness.Handlers.Where(h => h.CanHandle(request)).ToList();
            RoutingDecision decision = harness.Select(DispatchHarness.CreateSkillRequest(request));

            Assert.True(claimers.Count >= 1,
                $"No handler claims intent '{intentName}'");

            Assert.True(claimers.Contains(decision.Handler),
                $"Harness did not select a claimer for intent '{intentName}' " +
                $"(selected: {decision.Handler?.GetType().Name ?? "none"})");

            if (claimers.Count > 1)
            {
                Assert.True(multiOwnerAllowlist.Contains(intentName),
                    $"Intent '{intentName}' claimed by [{string.Join(", ", claimers.Select(c => c.GetType().Name))}] " +
                    $"but is not in the multi-owner allowlist");
            }
        }
    }

    // JF-901 ownership pin beside the family guard above: the bare built-in
    // AMAZON.LoopOnIntent ("attiva il loop" on device; Amazon's loop-THIS-track
    // convention) must be owned by the repeat-ONE handler alone, and
    // LoopOnIntentHandler (the custom LoopAllOnIntent) must not claim it, so
    // registration order can never pick between two handlers applying
    // different repeat modes.
    [Fact]
    public void AmazonLoopOn_HasExactlyOneOwner_TheRepeatOneHandler_Jf901()
    {
        using var harness = new DispatchHarness();
        IntentRequest request = IntentProbe(IntentNames.AmazonLoopOn);

        List<BaseHandler> claimers = harness.Handlers.Where(h => h.CanHandle(request)).ToList();
        Assert.IsType<LoopSongOnIntentHandler>(Assert.Single(claimers));

        RoutingDecision decision = harness.Select(DispatchHarness.CreateSkillRequest(request));
        Assert.IsType<LoopSongOnIntentHandler>(decision.Handler);
    }

    // Every CUSTOM intent declared in ANY embedded interaction model has a registered
    // handler owner. Catches model drift: an intent in a model with no handler routes
    // to the controller's CouldNotUnderstand tell at runtime. No allowlist: a custom
    // intent this skill publishes must be answerable (the JF-450 loop intents were the
    // last exceptions and are now claimed by the loop handlers).
    [Fact]
    public void EveryModelCustomIntent_HasARegisteredOwner()
    {
        using var harness = new DispatchHarness();

        foreach ((string locale, string intentName) in ModelIntents)
        {
            if (intentName.StartsWith("AMAZON.", StringComparison.Ordinal))
            {
                continue; // Built-ins may be unhandled by design.
            }

            bool claimed = harness.Handlers.Any(h => h.CanHandle(IntentProbe(intentName)));
            Assert.True(claimed,
                $"Locale {locale} declares intent '{intentName}' but no handler claims it");
        }
    }

    // Reverse check: every handler-claimed intent appears in at least one embedded
    // model (custom and AMAZON built-ins alike). Catches handlers that claim intent
    // names the models never declare, which Amazon therefore never routes to the skill.
    [Fact]
    public void EveryClaimedIntent_AppearsInSomeModel()
    {
        var modelIntentSet = new HashSet<string>(
            ModelIntents.Select(m => m.IntentName),
            StringComparer.Ordinal);

        // The one documented exception: PlayIntent's intent NAME is declared in no
        // model (JF-451), and since JF-983 the handler no longer claims the
        // hardware Play button either (ResumeIntentHandler owns the tap), so the
        // handler is production-unreachable; it is kept as the JF-451-era intent
        // leg and still fires for the constructed intent probe in
        // EveryRegisteredHandler_FiresForAtLeastOneProbeRequest. SetReminderIntent
        // is declared in all 17 models since JF-451; AMAZON.RepeatIntent returned
        // in JF-562 (restart-current-track semantics, replacing the
        // JF-451-deleted now-playing variant) and is declared in all 17 models
        // again.
        var notInModelAllowlist = new HashSet<string>(
            new[] { "PlayIntent" }, StringComparer.Ordinal);

        var claimed = EnumerateIntentNameConstants()
            .ToHashSet(StringComparer.Ordinal);

        var missing = claimed
            .Where(n => !notInModelAllowlist.Contains(n) && !modelIntentSet.Contains(n))
            .ToList();
        Assert.True(missing.Count == 0,
            "Handler-claimed intents not declared in any model: " + string.Join(", ", missing));

        // Staleness guard: an allowlisted intent that a model now declares must be
        // removed.
        var stale = notInModelAllowlist
            .Where(n => modelIntentSet.Contains(n))
            .ToList();
        Assert.True(stale.Count == 0,
            "These allowlisted intents are now declared in a model; " +
            "remove them from notInModelAllowlist: " + string.Join(", ", stale));
    }

    // Dead-code detector: every REGISTERED handler fires CanHandle for at least one
    // constructed probe request. A handler that cannot fire is unreachable code (the
    // FallbackIntentHandler incident class).
    [Fact]
    public void EveryRegisteredHandler_FiresForAtLeastOneProbeRequest()
    {
        using var harness = new DispatchHarness();

        var deadHandlers = new HashSet<BaseHandler>(harness.Handlers);
        foreach (Request probe in BuildAllProbes())
        {
            foreach (BaseHandler handler in harness.Handlers)
            {
                if (handler.CanHandle(probe))
                {
                    deadHandlers.Remove(handler);
                }
            }
        }

        Assert.True(deadHandlers.Count == 0,
            "Handlers that never fire for any probe (dead code; if intentional, give " +
            "the handler a probe in BuildAllProbes and document why): " +
            string.Join(", ", deadHandlers.Select(h => h.GetType().Name)));
    }

    // An IntentRequest with FindSongSessionData force-routes to FindSongIntentHandler
    // even when the NLU intent name would otherwise route elsewhere (short replies like
    // "family" get misrouted to ShowMoreIntent while a FindSong dialog is open).
    [Fact]
    public void FindSongSession_ActiveIntentRequest_ForceRoutesToFindSong()
    {
        using var harness = new DispatchHarness();

        var skillRequest = DispatchHarness.CreateSkillRequest(
            IntentProbe(IntentNames.ShowMore), // Would route to ShowMoreIntentHandler
            sessionAttributes: SessionWithFindSongData());

        RoutingDecision decision = harness.Select(skillRequest);

        Assert.IsType<FindSongIntentHandler>(decision.Handler);
        Assert.True(decision.ForceRouted);
    }

    // The 2026-08-21 incident mirror: a SessionEndedRequest carrying FindSong
    // attributes must fall through to SessionEndedRequestHandler. The pre-fix
    // controller force-routed it to FindSongIntentHandler, whose HandleAsync cast the
    // request to IntentRequest and crashed with InvalidCastException.
    [Fact]
    public async Task FindSongSession_SessionEndedRequest_FallsThroughToSessionEndedHandler_NoCast()
    {
        using var harness = new DispatchHarness();
        harness.EnableExecution();

        var skillRequest = DispatchHarness.CreateSkillRequest(
            new SessionEndedRequest(),
            sessionAttributes: SessionWithFindSongData());

        RoutingDecision decision = await harness.DispatchAsync(skillRequest);

        Assert.IsType<SessionEndedRequestHandler>(decision.Handler);
        Assert.False(decision.ForceRouted);
        Assert.NotNull(decision.Response); // No InvalidCastException.
    }

    // An unknown intent name selects no handler; the controller answers with the
    // CouldNotUnderstand tell. FallbackIntentHandler does NOT claim arbitrary intent
    // names (only AMAZON.FallbackIntent), so NLU-level fallbacks are its only input.
    [Fact]
    public void UnknownIntentName_SelectsNoHandler()
    {
        using var harness = new DispatchHarness();

        RoutingDecision decision = harness.Select(
            DispatchHarness.CreateSkillRequest(IntentProbe("NotARealIntent")));

        Assert.Null(decision.Handler);
        Assert.False(decision.ForceRouted);
    }

    // The former CanHandle tie, resolved by JF-983 (issue #48): the hardware
    // PlaybackController Play button used to be claimed by BOTH PlayIntentHandler
    // and ResumeIntentHandler, with alphabetical registration making
    // PlayIntentHandler win; its Enqueue-the-current-item / Empty arms made the
    // tap an intermittent silent no-op after a pause. Amazon documents
    // PlayCommandIssued as "sent when the user uses (play) to start or resume
    // playback", which is the resume ladder ResumeIntentHandler owns, so
    // PlayIntentHandler's tap claim was REMOVED and ResumeIntentHandler is the
    // sole claimer. This pin holds the new ownership; re-adding a second claimer
    // reintroduces an alphabetical coin flip, which this test forces into
    // conscious review.
    [Fact]
    public void HardwarePlayButton_RoutesToResumeIntentHandler_SoleClaimer()
    {
        using var harness = new DispatchHarness();
        PlaybackControllerRequest request = TestHelpers.CreatePlayCommand();

        List<BaseHandler> claimers = harness.Handlers.Where(h => h.CanHandle(request)).ToList();
        Assert.Single(claimers);
        Assert.IsType<ResumeIntentHandler>(claimers[0]);

        RoutingDecision decision = harness.Select(DispatchHarness.CreateSkillRequest(request));
        Assert.IsType<ResumeIntentHandler>(decision.Handler);
        Assert.False(decision.ForceRouted);
    }

    // The JF-419 shape through the full harness path: a warming song index makes a
    // dispatched FindSong request answer with the session-ending SkillWarmingUp tell
    // (the RequestPipeline owns the translation; see its SkillWarmingUpException catch).
    [Fact]
    public async Task WarmingSongIndex_FindSongDispatch_ProducesWarmingTell()
    {
        using var harness = new DispatchHarness();

        // The index is present but still loading (IsReady=false, IsDisabled=false):
        // the exact state IndexWarmingGate.EnsureReady refuses.
        harness.OverrideDependency(Mock.Of<ISongNgramIndex>(
            i => i.IsReady == false && i.IsDisabled == false));

        Entities.User user = harness.EnableExecution();

        var skillRequest = DispatchHarness.CreateSkillRequest(
            IntentProbe(IntentNames.FindSongIntent),
            context: DispatchHarness.CreateExecutionContext(user));

        RoutingDecision decision = await harness.DispatchAsync(skillRequest);

        Assert.IsType<FindSongIntentHandler>(decision.Handler);
        Assert.NotNull(decision.Response);
        Assert.True(decision.Response.Response.ShouldEndSession);

        string speech = TestHelpers.GetSpeechText(decision.Response);
        Assert.Contains(ResponseStrings.Get("SkillWarmingUp", "en-US"), speech, StringComparison.OrdinalIgnoreCase);
    }

    private static IntentRequest IntentProbe(string intentName)
        => new()
        {
            Intent = new Intent { Name = intentName },
            Locale = "en-US",
            RequestId = "test-req"
        };

    private static Dictionary<string, object> SessionWithFindSongData()
        => new() { [DispatchHarness.FindSongSessionKey] = "{}" };

    /// <summary>
    /// Enumerates all string constants declared on IntentNames (intent names and
    /// AMAZON.* built-ins), excluding ProactiveSubscriptionChanged (a request type,
    /// not an intent name). Delegates to the production-side reflection property so
    /// the enumeration logic exists once (the simulator's known-intent list reads
    /// the same source).
    /// </summary>
    private static IEnumerable<string> EnumerateIntentNameConstants()
        => IntentNames.AllIntentNames;

    /// <summary>
    /// (locale, intent name) for every intent declared in every embedded locale
    /// interaction model, via the same manifest enumeration production uses.
    /// Memoized once per test-assembly run: the embedded models are immutable at
    /// test runtime, and each full pass parses every embedded model JSON (the full
    /// LINQ-to-JSON DOM), which three consumers were each repeating.
    /// </summary>
    private static readonly IReadOnlyList<(string Locale, string IntentName)> ModelIntents = LoadModelIntents();

    private static IReadOnlyList<(string Locale, string IntentName)> LoadModelIntents()
    {
        var results = new List<(string Locale, string IntentName)>();
        var assembly = typeof(global::Jellyfin.Plugin.AlexaSkill.Util).Assembly;

        foreach (Tuple<string, string> model in TestLocales.Models())
        {
            using Stream? stream = assembly.GetManifestResourceStream(model.Item2);
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream!);
            var root = JObject.Parse(reader.ReadToEnd());

            foreach (JToken? intent in root["languageModel"]?["intents"] ?? Enumerable.Empty<JToken>())
            {
                string? name = intent?["name"]?.ToString();
                if (!string.IsNullOrEmpty(name))
                {
                    results.Add((model.Item1, name!));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Builds the probe set covering every request shape the handler ecosystem must
    /// handle: all IntentNames constants, every intent declared in any embedded model
    /// (both directions of model drift get probed), and every non-intent request type.
    /// Extend this when a new request shape appears; the dead-code detector fails with
    /// the handler name until a probe covers it.
    /// </summary>
    private static List<Request> BuildAllProbes()
    {
        var probes = new List<Request>();

        var intentNames = EnumerateIntentNameConstants()
            .Concat(ModelIntents.Select(m => m.IntentName))
            .ToHashSet(StringComparer.Ordinal);

        foreach (string intentName in intentNames)
        {
            probes.Add(IntentProbe(intentName));
        }

        // LaunchRequest (no Task) → LaunchRequestHandler.
        probes.Add(new LaunchRequest { Locale = "en-US" });

        // LaunchRequest with a Task → SkillConnectionHandler.
        probes.Add(new LaunchRequest
        {
            Locale = "en-US",
            Task = new LaunchRequestTask { Name = "PlayFavorites" }
        });

        // SessionEndedRequest → SessionEndedRequestHandler.
        probes.Add(new SessionEndedRequest());

        // SystemExceptionRequest → ExceptionHandler.
        probes.Add(new SystemExceptionRequest());

        // AplUserEventRequest → AplUserEventHandler.
        probes.Add(new AplUserEventRequest { Arguments = new JArray() });

        // AudioPlayer events.
        foreach (string audioType in new[]
        {
            "AudioPlayer.PlaybackStarted",
            "AudioPlayer.PlaybackFinished",
            "AudioPlayer.PlaybackNearlyFinished",
            "AudioPlayer.PlaybackStopped",
            "AudioPlayer.PlaybackFailed"
        })
        {
            probes.Add(new AudioPlayerRequest { Type = audioType });
        }

        // PlaybackController hardware Play button (the JF-983 sole-claimer case).
        probes.Add(TestHelpers.CreatePlayCommand());

        // ProactiveSubscriptionChanged → ProactiveSubscriptionChangedHandler.
        probes.Add(new ProactiveSubscriptionChangedProbeRequest());

        return probes;
    }

    /// <summary>
    /// Probe request for ProactiveSubscriptionChangedHandler: Request.Type is settable
    /// on the base class and the handler matches the type string.
    /// </summary>
    private sealed class ProactiveSubscriptionChangedProbeRequest : Request
    {
        public ProactiveSubscriptionChangedProbeRequest()
        {
            Type = IntentNames.ProactiveSubscriptionChanged;
        }
    }
}
