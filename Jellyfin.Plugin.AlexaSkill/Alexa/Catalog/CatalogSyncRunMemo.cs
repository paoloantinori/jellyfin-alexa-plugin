#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;

/// <summary>
/// The run-scoped catalog-payload memo for ONE SyncUserLibraryAsync run
/// (JF-513.3 item 2, JF-717, JF-947): a single instance per run, receiving
/// each type's once-per-run item-tuples hash from the JF-727 sourcing loop
/// and consulted inside SyncCatalogForLocaleAsync by every locale leg. TWO
/// layers, ONE decision owner. The BYTE-keyed layer (JF-717) maps
/// "{type}:{catalogId}:{SHA256 of the serialized payload bytes}" to the
/// version a SUCCESSFUL upload minted (recorded only after success, the
/// JF-703 addendum: recording before it made a failed upload followed by
/// the leg-level 401 retry hash-skip a version that was never minted); it
/// stays the DECISION OF RECORD for "already uploaded this run" because
/// byte-identical payloads can span DIFFERENT locale prefixes (the
/// no-generator cluster, e.g. en and hi, whose synonym families are both
/// empty), which an input key carrying the prefix can never see, so the
/// upload and skip decisions must keep reading these bytes exactly as
/// they did before JF-947. The INPUT-keyed layer (JF-947) maps the payload
/// INPUT key (<see cref="BuildInputKey"/>) to the minted version plus the
/// payload's serialized byte length; a hit proves the leg's build inputs
/// are identical to an earlier leg's and the build is a pure function of
/// those inputs, so the serialized bytes, their byte-keyed decision and
/// their length are identical too, and the leg returns the recorded pair
/// WITHOUT building, serializing or hashing. The input layer records at
/// exactly the two points the byte layer's semantics already cover: right
/// after a successful upload, and on a byte-keyed hit (whose input class
/// then skips the build on its later legs as well), always under the
/// RESOLVED catalog id, so an input-key hit always implies a byte-keyed
/// entry this run already minted. Soundness rest: the item-tuples hash is
/// minted once per type per run by the sourcing loop over the same list
/// instance every locale leg passes to the build, and nothing writes to
/// that list between sourcing and the legs (the song row's name rewrite
/// happens inside its FetchItems, before the hash is minted), so the hash
/// cannot describe an input a later build does not consume.
/// </summary>
internal sealed class CatalogSyncRunMemo
{
    private readonly Dictionary<string, string> _mintedVersionsByPayload = new(StringComparer.Ordinal);

    private readonly Dictionary<string, (string Version, long PayloadBytes)> _mintedByInputKey = new(StringComparer.Ordinal);

    private readonly Dictionary<CatalogType, string> _itemTuplesHashByType = new();

    /// <summary>
    /// Records a type's item-tuples hash (JF-947). Called exactly once per
    /// type per run by the JF-727 sourcing loop, right after the row's items
    /// materialize; that loop is the structural owner of the once-per-run
    /// invariant (the locale legs never re-fetch, so they never need to
    /// re-hash).
    /// </summary>
    /// <param name="type">The catalog type the items belong to.</param>
    /// <param name="hash">The hash of the row's (Id, Name) tuples.</param>
    internal void RecordItemTuplesHash(CatalogType type, string hash) => _itemTuplesHashByType[type] = hash;

    /// <summary>
    /// The recorded per-type item-tuples hash, or empty when the type has no
    /// sourcing row at all this run (the Song opt-out; a zero-item row still
    /// records the real empty-stream hash). Legs return on zero items before
    /// the memo consult and gated-out types run no legs, so the empty
    /// fallback is never consulted as a real input.
    /// </summary>
    /// <param name="type">The catalog type.</param>
    /// <returns>The recorded hash, or the empty string.</returns>
    internal string ItemTuplesHash(CatalogType type) =>
        _itemTuplesHashByType.TryGetValue(type, out string? hash) ? hash : string.Empty;

    /// <summary>
    /// Composes the input key for one locale leg's payload build (JF-947):
    /// "{type}:{catalogId}:{LocalePrefix.Of(locale)}:{itemTuplesHash}", plus
    /// every term the build reads that can vary between two legs of the same
    /// run. The prefix covers the phonetic synonym generators (they dispatch
    /// on the prefix, never the full locale); the audiobook leg's generic
    /// word is the ONE catalog-seed term keyed by the full locale; the Song
    /// leg's user synonym toggle is the one user-controlled input the song
    /// generator reads at build time (a mid-run flip must not let a later
    /// leg ride an earlier leg's mint). Everything else the build consumes
    /// is run-constant by construction: the items (the shared sourced list),
    /// the seed lists (process-lifetime Lazy) and the value cap. The
    /// catalogId term is whatever the caller holds at the moment: the
    /// pre-build consult passes the still-unresolved STORED id (empty on an
    /// input class's minting leg, where a miss is guaranteed because
    /// recorded keys always carry the resolved id), while both record sites
    /// pass the resolved id.
    /// </summary>
    /// <param name="type">The catalog type being built.</param>
    /// <param name="catalogId">The catalog id term for this consult or record.</param>
    /// <param name="locale">The leg's full Alexa locale.</param>
    /// <param name="user">The plugin user whose song synonym toggle applies.</param>
    /// <returns>The input key.</returns>
    internal string BuildInputKey(CatalogType type, string? catalogId, string locale, Entities.User user)
    {
        string key = $"{type}:{catalogId ?? string.Empty}:{LocalePrefix.Of(locale)}:{ItemTuplesHash(type)}";

        if (type == CatalogType.Audiobook && CatalogSeedEnrichment.GenericAudiobookWord(locale) is { } genericWord)
        {
            key = $"{key}:{genericWord}";
        }

        if (type == CatalogType.Song)
        {
            key = $"{key}:{user.CatalogSongSynonymsEnabled}";
        }

        return key;
    }

    /// <summary>
    /// Whether an earlier leg with these exact payload inputs already
    /// uploaded this run (JF-947): a hit returns the minted version and the
    /// payload's serialized byte length without building, serializing or
    /// hashing.
    /// </summary>
    /// <param name="inputKey">The key from <see cref="BuildInputKey"/>.</param>
    /// <param name="minted">The recorded version and byte length on a hit.</param>
    /// <returns>True when the inputs were already uploaded this run.</returns>
    internal bool TryGetByInput(string inputKey, out (string Version, long PayloadBytes) minted) =>
        _mintedByInputKey.TryGetValue(inputKey, out minted);

    /// <summary>
    /// Records an input key's minted version and payload byte length
    /// (JF-947). Called ONLY where the byte layer's semantics already cover
    /// the payload: right after a successful upload, and on a byte-keyed
    /// hit (so a byte-collision input class's later legs skip the build
    /// too). The caller must pass the RESOLVED catalog id inside the key.
    /// </summary>
    /// <param name="inputKey">The key from <see cref="BuildInputKey"/>.</param>
    /// <param name="version">The version the run minted for these inputs.</param>
    /// <param name="payloadBytes">The payload's serialized byte length.</param>
    internal void RecordInput(string inputKey, string version, long payloadBytes) =>
        _mintedByInputKey[inputKey] = (version, payloadBytes);

    /// <summary>
    /// Whether this exact serialized payload was already minted this run
    /// (JF-717), i.e. the decision of record for skipping the version
    /// upload.
    /// </summary>
    /// <param name="payloadKey">The byte key "{type}:{catalogId}:{payloadHash}".</param>
    /// <param name="version">The minted version on a hit.</param>
    /// <returns>True when the payload was already uploaded this run.</returns>
    internal bool TryGetByPayload(string payloadKey, [NotNullWhen(true)] out string? version) =>
        _mintedVersionsByPayload.TryGetValue(payloadKey, out version);

    /// <summary>
    /// Records a byte key's minted version (JF-717). Called ONLY after a
    /// successful upload (the JF-703 addendum: an attempted-but-failed
    /// upload must not be recorded, or the leg-level 401 retry would
    /// hash-skip a version that was never minted).
    /// </summary>
    /// <param name="payloadKey">The byte key "{type}:{catalogId}:{payloadHash}".</param>
    /// <param name="version">The version the successful upload minted.</param>
    internal void RecordPayload(string payloadKey, string version) =>
        _mintedVersionsByPayload[payloadKey] = version;
}
