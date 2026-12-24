using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Controller;

/// <summary>
/// The device-facing HTTP-method parity lint (JF-950 lesson, 2026-11-28):
/// the Echo's AudioPlayer fetcher HEAD-probes stream URLs before fetching
/// (undocumented Amazon client behavior, learned from the live round); the
/// legacy Jellyfin static endpoints answer HEAD with 200 + full headers, so a
/// GET-only replacement route breaks the device with
/// MEDIA_ERROR_SERVICE_UNAVAILABLE while unit tests stay green (the 405 fires
/// in the ROUTING layer, which method-level unit tests never execute) and the
/// endpoint logs stay silent (no action runs). THE INVARIANT: every [HttpGet]
/// route a device-facing controller serves to the AudioPlayer carries a
/// matching [HttpHead] with the SAME template. The rosters below are
/// typeof-anchored (the WarmingGateCoverageTests convention): renaming or
/// deleting a roster controller breaks THIS project's compile instead of
/// leaving a vacuously green suite behind. There is no mechanical ground
/// truth for "the Echo fetches this controller's URLs" (it is a behavioral
/// fact), so when a NEW controller starts serving URLs the AudioPlayer
/// fetches directly, the same change that introduces it must add it to the
/// roster.
/// JF-1018 (2026-12-24): VideoAudioController left the blanket exempt roster.
/// The audio-speed route family is AudioPlayer-served, and its Architecture B
/// progressive MP3 route answers from the cache alone on HEAD (never launches
/// an encode), so it is the controller's first route that CARRIES a HEAD
/// twin; the rest of the controller stays HEAD-free per the original
/// exemption, now enforced per ACTION instead of per controller (the
/// <see cref="AudioPlayerServedVideoAudioActions"/> roster below, name-anchored
/// so renaming the route breaks the compile rather than silently dropping
/// its HEAD guard).
/// </summary>
public class DeviceFacingHttpGetHeadLintTests
{
    /// <summary>
    /// The controllers whose routes the ECHO's AUDIOPLAYER fetches directly
    /// (the fetcher that HEAD-probes). The stream/image proxy family: its
    /// actions are cheap upstream fetches, so a HEAD execution costs one
    /// loopback request.
    /// </summary>
    private static readonly Type[] AudioPlayerFetchedControllers =
    {
        typeof(Jellyfin.Plugin.AlexaSkill.Controller.StreamProxyController),
    };

    /// <summary>
    /// The VideoAudioController actions the ECHO's AUDIOPLAYER fetches
    /// directly (JF-1018 Architecture B: the paced progressive MP3 serve).
    /// These MUST carry matching templated GET+HEAD pairs, and their HEAD
    /// arm must stay cheap (the route answers HEAD from the cache alone and
    /// never launches ffmpeg; the controller-side contract that keeps it
    /// cheap is pinned by the speed-MP3 controller tests).
    /// Name-anchored (the WarmingGateCoverageTests convention): renaming or
    /// deleting the action breaks the compile.
    /// </summary>
    private static readonly string[] AudioPlayerServedVideoAudioActions =
    {
        nameof(Jellyfin.Plugin.AlexaSkill.Controller.VideoAudioController.StreamAudioSpeedProgressive),
    };

    /// <summary>
    /// DOCUMENTED EXEMPTION (the 2026-11-28 live round's second lesson,
    /// scoped per action since JF-1018): every VideoAudioController action
    /// NOT in <see cref="AudioPlayerServedVideoAudioActions"/> serves the
    /// VideoApp path (which does not HEAD-probe, proven by years of
    /// on-device audiobook/movie playback through these endpoints with
    /// GET-only routing) or is a frozen legacy compat route, and its action
    /// LAUNCHES FFMPEG (concat, transcode, segment serving): a HEAD twin
    /// would execute the full encode to discard the body. The exemption is
    /// ENFORCED from the other side by
    /// <see cref="VideoAppOnly_Exempt_Actions_Carry_No_HttpHead"/>. If any
    /// other VideoAudio route is ever served to the AudioPlayer path, the
    /// same change that introduces it must add it to
    /// <see cref="AudioPlayerServedVideoAudioActions"/> with a cheap HEAD
    /// arm, not route through the proxy.
    /// </summary>
    private static IEnumerable<MethodInfo> VideoAppOnlyExemptActions(Type controller)
        => DeclaredActions(new[] { controller })
            .Where(m => !AudioPlayerServedVideoAudioActions.Contains(m.Name, StringComparer.Ordinal));

    /// <summary>
    /// The shared scan: the roster controllers' declared public instance
    /// actions, the single home for the reflection machinery both facts use.
    /// </summary>
    private static IEnumerable<MethodInfo> DeclaredActions(Type[] controllers)
        => controllers.SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));

    [Fact]
    public void Every_DeviceFacing_HttpGet_Route_Has_A_Matching_HttpHead()
    {
        var offenders = new List<string>();
        foreach (MethodInfo method in DeclaredActions(AudioPlayerFetchedControllers))
        {
            CollectHttpGetWithoutHead(method, offenders);
        }

        AssertNoOffenders(
            "Device-facing GET routes without a HEAD twin (the Echo HEAD-probes stream URLs; a GET-only route 405s at the routing layer and the device aborts): ",
            offenders);
    }

    /// <summary>
    /// The AudioPlayer-served VideoAudio actions (the JF-1018 roster) carry
    /// the same templated GET+HEAD pair the proxy family carries.
    /// </summary>
    [Fact]
    public void AudioPlayerServed_VideoAudio_Actions_Have_A_Matching_HttpHead()
    {
        MethodInfo[] actions = DeclaredActions(new[]
        {
            typeof(Jellyfin.Plugin.AlexaSkill.Controller.VideoAudioController),
        }).ToArray();

        // Roster integrity first (the typeof-anchor convention): a renamed or
        // deleted action must fail HERE with the roster's name, not pass
        // vacuously through a stale string.
        Assert.All(AudioPlayerServedVideoAudioActions, name => Assert.True(
            actions.Any(a => string.Equals(a.Name, name, StringComparison.Ordinal)),
            $"the AudioPlayer-served roster names action '{name}', which no longer exists on VideoAudioController; update the roster"));

        var offenders = new List<string>();
        foreach (MethodInfo method in actions.Where(a => AudioPlayerServedVideoAudioActions.Contains(a.Name, StringComparer.Ordinal)))
        {
            CollectHttpGetWithoutHead(method, offenders);
        }

        AssertNoOffenders(
            "AudioPlayer-served VideoAudio GET routes without a HEAD twin (the Echo HEAD-probes stream URLs; a GET-only route 405s at the routing layer and the device aborts): ",
            offenders);
    }

    /// <summary>
    /// The shared offender scan of the GET-without-HEAD facts: every
    /// templated [HttpGet] needs a matching templated [HttpHead]; a
    /// template-less [HttpGet] is itself the offender (relying on the
    /// class-level route is what the 2026-11-28 first fix attempt got
    /// wrong).
    /// </summary>
    private static void CollectHttpGetWithoutHead(MethodInfo method, List<string> offenders)
    {
        var gets = method.GetCustomAttributes<HttpGetAttribute>().ToList();
        if (gets.Count == 0)
        {
            return;
        }

        var heads = method.GetCustomAttributes<HttpHeadAttribute>().ToList();
        foreach (HttpGetAttribute get in gets)
        {
            if (string.IsNullOrEmpty(get.Template))
            {
                offenders.Add(
                    $"{Name(method)} carries a template-less [HttpGet]; template the GET itself and give it an [HttpHead] with the SAME template "
                    + "(relying on the class-level route is what the 2026-11-28 first fix attempt got wrong)");
            }
            else if (!heads.Any(h => string.Equals(h.Template, get.Template, StringComparison.Ordinal)))
            {
                offenders.Add($"{Name(method)} [HttpGet(\"{get.Template}\")] has no [HttpHead] with the same template");
            }
        }
    }

    /// <summary>
    /// The template-less [HttpHead] does NOT combine with a templated [HttpGet]
    /// (the first fix attempt of the 2026-11-28 round failed exactly there:
    /// the 405 kept answering Allow: GET). Pin that shape so nobody reintroduces
    /// it thinking it is the minimal form.
    /// </summary>
    [Fact]
    public void DeviceFacing_HttpHead_Twins_Are_Always_Templated()
    {
        var offenders = DeclaredActions(AudioPlayerFetchedControllers)
            .SelectMany(m => m.GetCustomAttributes<HttpHeadAttribute>().Select(h => new { Method = m, Head = h }))
            .Where(x => string.IsNullOrEmpty(x.Head.Template))
            .Select(x => $"{Name(x.Method)} carries a template-less [HttpHead]; it does not combine with a templated [HttpGet] route")
            .ToList();

        AssertNoOffenders(
            "Device-facing [HttpHead] attributes must carry an explicit template (a template-less [HttpHead] does NOT combine with a templated [HttpGet]; the route stays GET-only and the Echo's HEAD probe still 405s): ",
            offenders);
    }

    /// <summary>
    /// Enforces the documented exemption from the other side: the
    /// VideoApp-only (and frozen-legacy) VideoAudio actions must stay
    /// HEAD-free, because their actions launch ffmpeg and the VideoApp path
    /// never HEAD-probes.
    /// </summary>
    [Fact]
    public void VideoAppOnly_Exempt_Actions_Carry_No_HttpHead()
    {
        var offenders = VideoAppOnlyExemptActions(typeof(Jellyfin.Plugin.AlexaSkill.Controller.VideoAudioController))
            .Where(m => m.GetCustomAttributes<HttpHeadAttribute>().Any())
            .Select(m => $"{Name(m)} carries an [HttpHead]")
            .ToList();

        AssertNoOffenders(
            "VideoApp-only exempt actions must carry no [HttpHead] (their actions launch ffmpeg, so a HEAD twin would execute the full encode to discard the body; if the route must serve the AudioPlayer path, add it to the AudioPlayerServedVideoAudioActions roster with a cheap HEAD arm instead of the stream proxy): ",
            offenders);
    }

    private static string Name(MethodInfo method)
        => $"{method.DeclaringType!.Name}.{method.Name}";

    /// <summary>
    /// The shared assert tail: every fact collects offender strings and fails
    /// with its invariant context (kept verbatim at the call site) followed by
    /// the offender list.
    /// </summary>
    private static void AssertNoOffenders(string context, List<string> offenders)
        => Assert.True(offenders.Count == 0, context + string.Join("; ", offenders));
}
