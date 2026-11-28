#nullable enable

using System;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Catalog;

/// <summary>
/// JF-947 input-key composition pins. The full-sync behavior (a memo-hit
/// locale leg skipping the build, a differing-input leg building) is pinned
/// by LibrarySyncServiceInputMemoTests through the public seam; these unit
/// pins hold the KEY itself, whose exact composition the full seam cannot
/// isolate: the audiobook generic word is the one seed term keyed by the
/// FULL locale (no real locale pair shares a prefix and differs on the
/// word, so only an exact-string pin can prove the term rides the key),
/// the song synonym toggle is the one user-controlled build input, and the
/// catalog id term separates the still-unresolved stored id of a minting
/// leg from the resolved id every recorded key carries. The item-tuples
/// hash pin (reflection over the private static, the
/// ReadStoredPayloadContaining precedent) holds the discriminator the
/// soundness story rests on: name changes, id changes and ORDER changes
/// all change the hash, while a blank name is filtered exactly as the
/// build filters it (the shared CatalogItemTuples shape).
/// </summary>
public class CatalogSyncRunMemoTests
{
    private static Entities.User CreateUser() => Unit.TestHelpers.CreateSyncUser();

    /// <summary>
    /// The audiobook input key carries the per-full-locale generic word
    /// (de-DE "Hörbuch", en-* "audiobook"), it-IT carries none (its seed
    /// arm is the title list), and two locales agreeing on prefix AND word
    /// (en-US, en-GB) key identically while any pair differing on either
    /// term keys differently.
    /// </summary>
    [Fact]
    public void BuildInputKey_Audiobook_CarriesThePerLocaleGenericWord()
    {
        var memo = new CatalogSyncRunMemo();
        memo.RecordItemTuplesHash(CatalogType.Audiobook, "TUPLES");
        var user = CreateUser();

        Assert.Equal("Audiobook:cat-1:de:TUPLES:Hörbuch", memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "de-DE", user));
        Assert.Equal("Audiobook:cat-1:it:TUPLES", memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "it-IT", user));

        // Same prefix AND same generic word: one input class.
        Assert.Equal(
            memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "en-US", user),
            memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "en-GB", user));

        // Differing prefix (and word): different input classes.
        Assert.NotEqual(
            memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "de-DE", user),
            memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "en-US", user));
        Assert.NotEqual(
            memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "en-US", user),
            memo.BuildInputKey(CatalogType.Audiobook, "cat-1", "es-US", user));
    }

    /// <summary>
    /// The song input key carries the user's synonym toggle (the one
    /// user-controlled input the song generator reads at build time), so a
    /// mid-run flip cannot let a later leg ride an earlier leg's mint.
    /// Non-song types key identically for both users.
    /// </summary>
    [Fact]
    public void BuildInputKey_Song_CarriesTheSynonymToggle_OtherTypesDoNot()
    {
        var memo = new CatalogSyncRunMemo();
        memo.RecordItemTuplesHash(CatalogType.Song, "TUPLES");
        memo.RecordItemTuplesHash(CatalogType.Artist, "TUPLES");
        var userOff = CreateUser();
        var userOn = CreateUser();
        userOn.CatalogSongSynonymsEnabled = true;

        Assert.Equal("Song:cat-1:it:TUPLES:False", memo.BuildInputKey(CatalogType.Song, "cat-1", "it-IT", userOff));
        Assert.Equal("Song:cat-1:it:TUPLES:True", memo.BuildInputKey(CatalogType.Song, "cat-1", "it-IT", userOn));

        Assert.Equal(
            memo.BuildInputKey(CatalogType.Artist, "cat-1", "it-IT", userOff),
            memo.BuildInputKey(CatalogType.Artist, "cat-1", "it-IT", userOn));
    }

    /// <summary>
    /// The catalog id term separates the pre-build consult of a minting leg
    /// (the still-unresolved stored id, null here) from the resolved id
    /// every recorded key carries, which is what guarantees the consult
    /// cannot hit before the catalog exists.
    /// </summary>
    [Fact]
    public void BuildInputKey_NullStoredId_DiffersFromTheResolvedId()
    {
        var memo = new CatalogSyncRunMemo();
        memo.RecordItemTuplesHash(CatalogType.Artist, "TUPLES");
        var user = CreateUser();

        Assert.Equal("Artist::it:TUPLES", memo.BuildInputKey(CatalogType.Artist, null, "it-IT", user));
        Assert.Equal("Artist:cat-1:it:TUPLES", memo.BuildInputKey(CatalogType.Artist, "cat-1", "it-IT", user));
    }

    /// <summary>
    /// The per-type item-tuples hash discriminates name changes, id changes
    /// and ORDER changes (FromItems dedups first-occurrence, so item order
    /// is semantic), and filters blank names exactly like the build (the
    /// shared CatalogItemTuples materialization both consume). Reflection
    /// over the private static, the ReadStoredPayloadContaining precedent:
    /// the method is an internal detail of the sourcing loop, but the
    /// discriminator quality is the memo's soundness story.
    /// </summary>
    [Fact]
    public void ComputeItemTuplesHash_DiscriminatesNameIdAndOrder_BlankNamesFiltered()
    {
        var method = typeof(LibrarySyncService).GetMethod(
            "ComputeItemTuplesHash",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.True(method != null, "LibrarySyncService.ComputeItemTuplesHash must still exist (this pin's lookup target)");

        string HashOf(params BaseItem[] items) =>
            (string)method!.Invoke(null, new object[] { items.ToList() })!;

        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();

        string baseline = HashOf(new MusicArtist { Name = "Mina", Id = idA }, new MusicArtist { Name = "P!nk", Id = idB });
        Assert.NotEqual(baseline, HashOf(new MusicArtist { Name = "Mina Addict", Id = idA }, new MusicArtist { Name = "P!nk", Id = idB }));
        Assert.NotEqual(baseline, HashOf(new MusicArtist { Name = "Mina", Id = Guid.NewGuid() }, new MusicArtist { Name = "P!nk", Id = idB }));
        Assert.NotEqual(baseline, HashOf(new MusicArtist { Name = "P!nk", Id = idB }, new MusicArtist { Name = "Mina", Id = idA }));

        // A blank-named item contributes nothing, exactly like the build's
        // tuple filter (the shared shape).
        Assert.Equal(baseline, HashOf(new MusicArtist { Name = "Mina", Id = idA }, new MusicArtist { Name = " ", Id = Guid.NewGuid() }, new MusicArtist { Name = "P!nk", Id = idB }));
    }
}
