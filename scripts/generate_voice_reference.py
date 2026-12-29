#!/usr/bin/env python3
"""Generate docs/VOICE_COMMANDS_BY_LOCALE.md from the 17 interaction models.

The complete per-locale invocation reference (JF-512). Unlike VOICE_COMMANDS.md
(the hand-maintained mirror that went stale twice, JF-459/JF-494), this doc is
EMITTED from model_<locale>.json so it cannot drift: every sample of every
intent of every locale, grouped by what the user wants to do, with slot
placeholders rendered as readable localized hints.

Body is user-facing: no handler/class/intent names outside the appendix.
The appendix maps every group heading and command label back to the intent
name in the model for maintainers.

Usage:
  python3 scripts/generate_voice_reference.py           # (re)write both docs
  python3 scripts/generate_voice_reference.py --check   # exit 1 if either is stale

The generator owns TWO mirrors (JF-548): docs/VOICE_COMMANDS_BY_LOCALE.md
(every sample of every intent) and VOICE_COMMANDS.md (the quick-reference
table; each locale section is EMITTED with a deterministic cap of
VOICE_COMMANDS_MAX_SAMPLES samples per intent, in model order, alphabetically
by intent title; the prose above the first locale section is hand-maintained
and preserved verbatim). The validate_interaction_models.py Phase 6 lint stays
as the semantic guard for the table.

Determinism: output depends only on the model JSONs (no timestamps), so
running twice produces no diff. CI runs --check in the validate-models job
and in release-build (wired 2026-09-12, JF-513.1).
"""

import argparse
import json
import re
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
MODELS_DIR = REPO / "Jellyfin.Plugin.AlexaSkill" / "Alexa" / "InteractionModel"
OUT_PATH = REPO / "docs" / "VOICE_COMMANDS_BY_LOCALE.md"
TABLE_PATH = REPO / "VOICE_COMMANDS.md"

# Quick-reference cap (JF-548): samples per intent in VOICE_COMMANDS.md, model
# order. The complete lists live in docs/VOICE_COMMANDS_BY_LOCALE.md.
VOICE_COMMANDS_MAX_SAMPLES = 6

# Locale display order for the BY-LOCALE doc: by language name. VOICE_COMMANDS.md
# is emitted in locale-code order instead (its pre-generator convention).
LOCALE_ORDER = [
    "ar-SA", "nl-NL", "en-AU", "en-CA", "en-GB", "en-IN", "en-US",
    "fr-CA", "fr-FR", "de-DE", "hi-IN", "it-IT", "ja-JP", "pt-BR",
    "es-ES", "es-MX", "es-US",
]

LANGUAGE_NAMES = {
    "ar": "Arabic", "nl": "Dutch", "en": "English", "fr": "French",
    "de": "German", "hi": "Hindi", "it": "Italian", "ja": "Japanese",
    "pt": "Portuguese", "es": "Spanish",
}

# Default invocation names. Source of truth: Jellyfin.Plugin.AlexaSkill/Config.cs
#   Config.LocaleInvocationNames["it-IT"] = "mia collezione"
#   Config.InvocationName = "jellyfin player"  (every other locale)
# A per-user custom invocation name set in the plugin replaces the default in
# ALL locales (Config.EffectiveInvocationName).
LOCALE_INVOCATION_NAMES = {"it-IT": "mia collezione"}
DEFAULT_INVOCATION_NAME = "jellyfin player"
CONFIG_CITATION = (
    "Defaults come from `Config.LocaleInvocationNames` (it-IT) and "
    "`Config.InvocationName` (all other locales) in "
    "`Jellyfin.Plugin.AlexaSkill/Config.cs`"
)

# Locales whose model carries an infinitive one-shot sample layer (JF-493),
# with the marker that opens those samples in that language.
INFINITIVE_MARKERS = {
    "it": "Di",
    "en": "to",
    "de": "Zu",
    "fr": "De",
}

# Documented one-shot carriers (CLAUDE.md "invocation name" section): only
# it-IT and the English locales have a verified phrasing; the other infinitive
# locales get the generic sentence with their marker named.
ONESHOT_EXAMPLES = {
    "it": 'Alexa, chiedi a mia collezione di suonare il brano <titolo del brano>',
    "en": "Alexa, ask jellyfin player to play the song <song title>",
}

# Stable grouping map: user-facing group heading -> ordered (intent, label) pairs.
# Built-ins are flagged True so the renderer can group the sample-less ones
# under a single note (Alexa understands them natively; the model adds no
# custom phrases, except it-IT StopIntent which carries 6 samples).
GROUPS = [
    ("Play music", [
        ("PlaySongIntent", "Play a song", False),
        ("PlayLibrarySongIntent", "Play a song by title (library)", False),
        ("PlayArtistSongsIntent", "Play an artist", False),
        ("PlayByGenreIntent", "Play by genre", False),
        ("PlayByDecadeIntent", "Play by decade", False),
        ("PlayMoodMusicIntent", "Play music for a mood", False),
        ("PlayPlaylistIntent", "Play a playlist", False),
        ("ShufflePlayIntent", "Shuffle a playlist", False),
        ("PlayRandomIntent", "Play something random", False),
        ("PlayLastAddedIntent", "Play recently added media", False),
    ]),
    ("Play albums", [
        ("PlayAlbumIntent", "Play an album", False),
    ]),
    ("Play videos", [
        ("PlayVideoIntent", "Play a video or movie", False),
        # JF-874: the catalog-backed wrapper twin (one-shot "chiedi a mia
        # collezione di mettere il film X"); same handler, it-IT only.
        ("PlayMovieIntent", "Play a movie (one-shot wrapper form)", False),
    ]),
    ("Episodes and series", [
        ("PlayEpisodeIntent", "Play an episode", False),
        ("PlayNextEpisodeIntent", "Play the next episode", False),
    ]),
    ("Podcasts", [
        ("PlayPodcastIntent", "Play a podcast", False),
    ]),
    ("Audiobooks", [
        ("PlayBookIntent", "Play an audiobook", False),
    ]),
    ("Photos", [
        ("ShowPhotoAlbumIntent", "Show a photo album slideshow", False),
    ]),
    ("Radio and live TV", [
        ("PlayRadioIntent", "Start radio mode", False),
        ("TurnRadioOnIntent", "Turn radio mode on", False),
        ("TurnRadioOffIntent", "Turn radio mode off", False),
        ("PlayChannelIntent", "Play a live TV channel", False),
    ]),
    ("Search", [
        ("SearchMediaIntent", "Search the library", False),
        ("FindSongIntent", "Find a song (multi-turn conversation)", False),
        ("FindSongByArtistIntent", "Find a song by an artist", False),
    ]),
    ("Queue and repeat", [
        ("AddToQueueIntent", "Add to the queue", False),
        ("PlayNextIntent", "Play next", False),
        ("AddCurrentToPlaylistIntent", "Add the current song to a playlist", False),
        ("AddSongToPlaylistIntent", "Add a song to a playlist", False),
        ("RemoveCurrentFromPlaylistIntent", "Remove the current song from a playlist", False),
        ("CreatePlaylistIntent", "Create a playlist", False),
        ("ClearQueueIntent", "Clear the queue", False),
        ("ListQueueIntent", "List the queue", False),
        ("LoopSongOnIntent", "Loop the current song", False),
        ("RepeatSingleOnIntent", "Repeat the current track", False),
        ("LoopAllOnIntent", "Repeat all", False),
        ("ShuffleAllOnIntent", "Shuffle queue", False),
        ("ShuffleAllOffIntent", "Turn shuffle off", False),
        ("LoopAllOffIntent", "Turn repeat off", False),
    ]),
    ("Favorites", [
        ("PlayFavoritesIntent", "Play favorites", False),
        ("MarkFavoriteIntent", "Mark as favorite", False),
        ("UnmarkFavoriteIntent", "Remove from favorites", False),
        ("RateItemIntent", "Rate what is playing", False),
    ]),
    ("Info and queries", [
        ("MediaInfoIntent", "Ask about what is playing", False),
        ("QueryArtistLibraryIntent", "Ask what the library has by an artist", False),
        # JF-926: the opt-in lyrics view (screen devices; needs synced lrc).
        ("ShowLyricsIntent", "Show the lyrics of the current song", False),
    ]),
    ("Browse and discover", [
        ("BrowseLibraryIntent", "Browse the library", False),
        ("RecommendIntent", "Get a recommendation", False),
        ("QueryRecentlyAddedIntent", "Ask what is new", False),
        ("ShowMoreIntent", "Show more", False),
    ]),
    ("Resume and continue", [
        ("ContinueWatchingIntent", "Continue watching or listening", False),
        ("InProgressMediaListIntent", "List what is in progress", False),
    ]),
    ("Playback control", [
        ("GoToChapterIntent", "Go to a chapter", False),
        ("SkipForwardBackIntent", "Skip forward or back", False),
        ("JumpToPositionIntent", "Jump to a position", False),
        ("SetPlaybackSpeedIntent", "Change the playback speed", False),
        # JF-1017 landed it-IT-only; JF-1027 phase 1 carried the family to all
        # 17 locales. The generator renders per-locale rows only where the
        # model declares it.
        ("PodcastAdvanceIntent", "Turn podcast auto-advance on or off", False),
        # JF-1027 phase 2: the second voice-setter row (per-user post-play behavior).
        ("PostPlayBehaviorIntent", "Set what happens when the music ends", False),
        # JF-1027 phase 3: the third voice-setter row (per-user music-play announce).
        ("AnnounceAudioPlaysIntent", "Announce the song title when music plays", False),
        ("FollowMeIntent", "Follow me (move playback here)", False),
        ("AMAZON.PauseIntent", "Pause", True),
        ("AMAZON.ResumeIntent", "Resume", True),
        ("AMAZON.StopIntent", "Stop", True),
        ("AMAZON.NextIntent", "Next track", True),
        ("AMAZON.PreviousIntent", "Previous track", True),
        ("AMAZON.ShuffleOnIntent", "Shuffle on", True),
        ("AMAZON.ShuffleOffIntent", "Shuffle off", True),
        ("AMAZON.StartOverIntent", "Start over", True),
        ("AMAZON.RepeatIntent", "Repeat", True),
        # JF-901: the built-in loop intents apply repeat-ONE (current track)
        # and repeat-OFF (clears both loop modes), never queue-wide repeat;
        # labels updated at JF-902 alongside the docs sync.
        ("AMAZON.LoopOnIntent", "Repeat the current track on", True),
        ("AMAZON.LoopOffIntent", "Repeat off", True),
    ]),
    ("Timers and reminders", [
        ("SleepTimerIntent", "Set a sleep timer", False),
        ("SetReminderIntent", "Set a reminder", False),
    ]),
    ("Account and voice", [
        ("LearnMyVoiceIntent", "Learn my voice", False),
        ("WhoAmIIntent", "Who am I", False),
    ]),
    ("Session and conversation", [
        ("AMAZON.HelpIntent", "Help", True),
        ("AMAZON.CancelIntent", "Cancel", True),
        ("AMAZON.FallbackIntent", "Fallback", True),
        ("AMAZON.YesIntent", "Yes", True),
        ("AMAZON.NoIntent", "No", True),
    ]),
]

# Readable localized placeholder for each slot name, by language prefix.
# The legend and the phrase bodies both use these; a slot missing here fails
# generation (new slots must get a hint, the same way new intents must get a
# group) so the doc can never degrade to raw identifiers.
SLOT_HINTS = {
    "en": {
        "photoAlbum": "photo album name",
        "song_query": "song title",
        "song": "song title", "librarySong": "song title", "musician": "artist name", "album": "album title",
        "book": "audiobook title", "genre": "music genre",
        "decade": "decade (the 80s)", "mood": "mood (relaxed, energetic)",
        "playlist_target": "playlist name", "playlist": "playlist name", "podcast_name": "podcast name",
        "title": "video or movie title", "channel": "channel name",
        "station": "radio station name", "series_name": "series name",
        "episode_position": "position (next, latest)",
        "season_number": "season number", "episode_number": "episode number",
        "chapter_number": "chapter number",
        "star_rating": "number of stars (1 to 5)",
        "direction": "ordinal (first, second)",
        "reminder_duration": "duration (5 minutes, 30 seconds, half an hour)", "reminder_time": "time (7 pm)",
        "media_type": "media type (music, video)",
        "media_info_type": "what to ask (title, artist, album)",
        "browse_category": "category (artists, albums, movies)",
        "query_type": "tracks or albums", "query": "what to search for", "filter": "filter word (rock, jazz)",
        "titleKeywords": "words from the song title", "username": "user name",
        "time_period": "time period (today, this week)",
        "seek_amount": "number", "seek_direction": "forward or back",
        "seek_unit": "seconds or minutes", "position_hours": "hours",
        "position_minutes": "minutes", "position_seconds": "seconds",
            "speed": "speed (normal, one and a half, double, faster)",
            "advance": "on or off",
            "postplay": "keep playing similar music, or stop",
            "announce": "announce the song, or don't announce",
            "sleep_duration": "duration (5 minutes, 30 seconds, half an hour)"
    },
    "it": {
        "photoAlbum": "nome dell'album di foto",
        "song_query": "titolo del brano",
        "song": "titolo del brano", "musician": "nome dell'artista",
        "librarySong": "titolo del brano",
        "album": "titolo dell'album", "book": "titolo dell'audiolibro",
        "genre": "genere musicale", "decade": "decennio (gli anni ottanta)",
        "mood": "umore (rilassato, energico)",
        "playlist_target": "nome della playlist", "playlist": "nome della playlist", "podcast_name": "nome del podcast",
        "title": "titolo del video o del film", "channel": "nome del canale",
        "movie": "titolo del film",
        "station": "nome della stazione radio", "series_name": "nome della serie",
        "episode_position": "posizione (prossimo, ultimo)",
        "season_number": "numero della stagione",
        "episode_number": "numero dell'episodio",
        "chapter_number": "numero del capitolo",
        "star_rating": "numero di stelle (da 1 a 5)",
        "direction": "ordinale (primo, secondo)",
        "reminder_duration": "durata (5 minuti, 30 secondi, mezz'ora)", "reminder_time": "ora (alle sette)",
        "media_type": "tipo di contenuto (musica, video)",
        "media_info_type": "informazione (titolo, artista, album)",
        "browse_category": "categoria (artisti, album, film)",
        "query_type": "brani o album", "query": "testo da cercare", "filter": "filtro (rock, jazz)",
        "titleKeywords": "parole del titolo del brano",
        "username": "nome dell'utente",
        "time_period": "periodo (oggi, questa settimana)",
        "seek_amount": "quantità", "seek_direction": "avanti o indietro",
        "seek_unit": "secondi o minuti", "position_hours": "ore",
        "position_minutes": "minuti", "position_seconds": "secondi",
            "speed": "velocità (normale, uno e mezzo, doppia, più veloce)",
            "advance": "attiva o disattiva",
            "postplay": "continua con musica simile oppure fermati",
            "announce": "annunciare il brano oppure non annunciare",
            "castTarget": "nome dell'altoparlante (cucina, salotto)",
            "sleep_duration": "durata (5 minuti, 30 secondi, mezz'ora)"
    },
    "de": {
        "photoAlbum": "Name des Fotoalbums",
        "song_query": "Songtitel",
        "song": "Titel des Liedes", "librarySong": "Titel des Liedes", "musician": "Name des Künstlers",
        "album": "Titel des Albums", "book": "Titel des Hörbuchs",
        "genre": "Musikgenre", "decade": "Jahrzehnt (die 80er)",
        "mood": "Stimmung (entspannt, energiegeladen)",
        "playlist_target": "playlist name", "playlist": "Name der Playlist", "podcast_name": "Name des Podcasts",
        "title": "Titel des Videos oder Films",
        "channel": "Name des Senders", "station": "Name des Radiosenders",
        "series_name": "Name der Serie", "episode_position": "Position (nächste, neueste)",
        "season_number": "Staffelnummer",
        "episode_number": "Episodennummer", "chapter_number": "Kapitelnummer",
        "star_rating": "Sternezahl (1 bis 5)",
        "direction": "Ordinalzahl (erstes, zweites)",
        "reminder_duration": "Dauer (5 Minuten, 30 Sekunden, eine halbe Stunde)",
        "reminder_time": "Uhrzeit (um 19 Uhr)",
        "media_type": "Medientyp (Musik, Video)",
        "media_info_type": "gewünschte Info (Titel, Künstler, Album)",
        "browse_category": "Kategorie (Künstler, Alben, Filme)",
        "query_type": "Titel oder Alben", "query": "Suchbegriff", "filter": "Filterwort (Rock, Jazz)",
        "titleKeywords": "Wörter aus dem Songtitel",
        "username": "Benutzername",
        "time_period": "Zeitraum (heute, diese Woche)",
        "seek_amount": "Anzahl", "seek_direction": "vor oder zurück",
        "seek_unit": "Sekunden oder Minuten", "position_hours": "Stunden",
        "position_minutes": "Minuten", "position_seconds": "Sekunden",
            "speed": "Geschwindigkeit (normal, eineinhalb, doppelt, schneller)",
            "advance": "aktivieren oder deaktivieren",
            "postplay": "ähnliche Musik weiterspielen, oder aufhören",
            "announce": "den Song ankündigen, oder nicht ankündigen",
            "sleep_duration": "Dauer (5 Minuten, 30 Sekunden, eine halbe Stunde)"
    },
    "es": {
        "photoAlbum": "nombre del álbum de fotos",
        "song_query": "título de la canción",
        "song": "título de la canción", "musician": "nombre del artista",
        "album": "título del álbum", "book": "título del audiolibro",
        "genre": "género musical", "decade": "década (los ochenta)",
        "mood": "ánimo (relajado, energético)",
        "playlist_target": "nombre de la lista", "playlist": "nombre de la lista",
        "podcast_name": "nombre del pódcast",
        "title": "título del vídeo o de la película",
        "channel": "nombre del canal", "station": "nombre de la emisora",
        "series_name": "nombre de la serie", "episode_position": "posición (próximo, último)",
        "season_number": "número de temporada",
        "episode_number": "número de episodio",
        "chapter_number": "número de capítulo",
        "star_rating": "número de estrellas (1 a 5)",
        "direction": "ordinal (primero, segundo)",
        "reminder_duration": "duración (5 minutos, 30 segundos, media hora)",
        "reminder_time": "hora (a las siete)",
        "media_type": "tipo de contenido (música, vídeo)",
        "media_info_type": "dato (título, artista, álbum)",
        "browse_category": "categoría (artistas, álbumes, películas)",
        "query_type": "canciones o álbumes", "query": "texto a buscar", "filter": "filtro (rock, jazz)",
        "titleKeywords": "palabras del título de la canción",
        "username": "nombre de usuario",
        "time_period": "periodo (hoy, esta semana)",
        "seek_amount": "cantidad", "seek_direction": "adelante o atrás",
        "seek_unit": "segundos o minutos", "position_hours": "horas",
        "position_minutes": "minutos", "position_seconds": "segundos",
            "speed": "velocidad (normal, uno y medio, doble, más rápido)",
            "advance": "activar o desactivar",
            "postplay": "seguir con música parecida, o detenerse",
            "announce": "anunciar la canción, o no anunciar",
            "sleep_duration": "duración (5 minutos, 30 segundos, media hora)"
    },
    "fr": {
        "photoAlbum": "nom de l'album photo",
        "song_query": "titre de la chanson",
        "song": "titre de la chanson", "musician": "nom de l'artiste",
        "album": "titre de l'album", "book": "titre du livre audio",
        "genre": "genre musical", "decade": "décennie (les années 80)",
        "mood": "ambiance (détendu, énergique)",
        "playlist_target": "playlist name", "playlist": "nom de la playlist", "podcast_name": "nom du podcast",
        "title": "titre de la vidéo ou du film",
        "channel": "nom de la chaîne",
        "station": "nom de la station de radio",
        "series_name": "nom de la série", "episode_position": "position (prochain, dernier)",
        "season_number": "numéro de saison",
        "episode_number": "numéro d'épisode",
        "chapter_number": "numéro de chapitre",
        "star_rating": "nombre d'étoiles (1 à 5)",
        "direction": "ordinal (premier, deuxième)",
        "reminder_duration": "durée (5 minutes, 30 secondes, une demi-heure)",
        "reminder_time": "heure (à 19 heures)",
        "media_type": "type de média (musique, vidéo)",
        "media_info_type": "information (titre, artiste, album)",
        "browse_category": "catégorie (artistes, albums, films)",
        "query_type": "chansons ou albums", "query": "texte à rechercher", "filter": "filtre (rock, jazz)",
        "titleKeywords": "mots du titre de la chanson",
        "username": "nom d'utilisateur",
        "time_period": "période (aujourd'hui, cette semaine)",
        "seek_amount": "quantité", "seek_direction": "en avant ou en arrière",
        "seek_unit": "secondes ou minutes", "position_hours": "heures",
        "position_minutes": "minutes", "position_seconds": "secondes",
            "speed": "vitesse (normale, un et demi, double, plus vite)",
            "advance": "activer ou désactiver",
            "postplay": "continuer avec une musique similaire, ou s'arrêter",
            "announce": "annoncer le titre, ou ne pas annoncer",
            "sleep_duration": "durée (5 minutes, 30 secondes, une demi-heure)"
    },
    "pt": {
        "photoAlbum": "nome do álbum de fotos",
        "song_query": "título da música",
        "song": "título da música", "musician": "nome do artista",
        "album": "título do álbum", "book": "título do audiolivro",
        "genre": "gênero musical", "decade": "década (anos 80)",
        "mood": "humor (relaxado, energético)",
        "playlist_target": "nome da playlist", "playlist": "nome da playlist", "podcast_name": "nome do podcast",
        "title": "título do vídeo ou do filme", "channel": "nome do canal",
        "station": "nome da estação de rádio",
        "series_name": "nome da série", "episode_position": "posição (próximo, último)",
        "season_number": "número da temporada",
        "episode_number": "número do episódio",
        "chapter_number": "número do capítulo",
        "star_rating": "número de estrelas (1 a 5)",
        "direction": "ordinal (primeiro, segundo)",
        "reminder_duration": "duração (5 minutos, 30 segundos, meia hora)", "reminder_time": "hora (às sete)",
        "media_type": "tipo de mídia (música, vídeo)",
        "media_info_type": "informação (título, artista, álbum)",
        "browse_category": "categoria (artistas, álbuns, filmes)",
        "query_type": "faixas ou álbuns", "query": "texto a procurar", "filter": "filtro (rock, jazz)",
        "titleKeywords": "palavras do título da música",
        "username": "nome do usuário",
        "time_period": "período (hoje, esta semana)",
        "seek_amount": "quantidade", "seek_direction": "avançar ou voltar",
        "seek_unit": "segundos ou minutos", "position_hours": "horas",
        "position_minutes": "minutos", "position_seconds": "segundos",
            "speed": "velocidade (normal, um e meio, dupla, mais rápido)",
            "advance": "ativar ou desativar",
            "postplay": "continuar com música parecida, ou parar",
            "announce": "anunciar a música, ou não anunciar",
            "sleep_duration": "duração (5 minutos, 30 segundos, meia hora)"
    },
    "nl": {
        "photoAlbum": "naam van het fotoalbum",
        "song_query": "nummer",
        "song": "titel van het nummer", "musician": "naam van de artiest",
        "album": "titel van het album", "book": "titel van het luisterboek",
        "genre": "muziekgenre", "decade": "decennium (jaren 80)",
        "mood": "stemming (relaxt, energiek)",
        "playlist_target": "playlist name", "playlist": "naam van de playlist", "podcast_name": "naam van de podcast",
        "title": "titel van de video of film",
        "channel": "naam van het kanaal",
        "station": "naam van het radiostation",
        "series_name": "naam van de serie", "episode_position": "positie (volgende, nieuwste)",
        "season_number": "seizoensnummer",
        "episode_number": "afleveringsnummer",
        "chapter_number": "hoofdstuknummer",
        "star_rating": "aantal sterren (1 tot 5)",
        "direction": "rangtelwoord (eerste, tweede)",
        "reminder_duration": "duur (5 minuten, 30 seconden, een half uur)",
        "reminder_time": "tijdstip (om 7 uur)",
        "media_type": "mediatype (muziek, video)",
        "media_info_type": "info (titel, artiest, album)",
        "browse_category": "categorie (artiesten, albums, films)",
        "query_type": "nummers of albums", "query": "zoektekst", "filter": "filterwoord (rock, jazz)",
        "titleKeywords": "woorden uit de songtitel",
        "username": "gebruikersnaam",
        "time_period": "periode (vandaag, deze week)",
        "seek_amount": "aantal", "seek_direction": "vooruit of terug",
        "seek_unit": "seconden of minuten", "position_hours": "uren",
        "position_minutes": "minuten", "position_seconds": "seconden",
            "speed": "snelheid (normaal, anderhalf, dubbel, sneller)",
            "advance": "in- of uitschakelen",
            "postplay": "vergelijkbare muziek blijven spelen, of stoppen",
            "announce": "het nummer aankondigen, of niet aankondigen",
            "sleep_duration": "duur (5 minuten, 30 seconden, een half uur)"
    },
    "ja": {
        "photoAlbum": "フォトアルバム名",
        "song_query": "曲名",
        "song": "曲名", "musician": "アーティスト名", "album": "アルバム名",
        "book": "オーディオブック名", "genre": "ジャンル",
        "decade": "年代 (80年代)", "mood": "ムード (リラックス、エネルギッシュ)",
        "playlist_target": "プレイリスト名", "playlist": "プレイリスト名", "podcast_name": "ポッドキャスト名",
        "title": "動画または映画のタイトル", "channel": "チャンネル名",
        "station": "ラジオ局名", "series_name": "シリーズ名", "episode_position": "位置（次、最新）",
        "season_number": "シーズン番号", "episode_number": "エピソード番号",
        "chapter_number": "チャプター番号", "direction": "順序 (最初、次)",
        "star_rating": "星の数 (1〜5)",
        "reminder_duration": "時間（5分、30秒、30分）", "reminder_time": "時刻 (7時)",
        "media_type": "メディアの種類 (音楽、ビデオ)",
        "media_info_type": "情報の種類 (タイトル、アーティスト、アルバム)",
        "browse_category": "カテゴリ (アーティスト、アルバム、映画)",
        "query_type": "トラックまたはアルバム", "query": "検索したい言葉", "filter": "フィルター（ロック、ジャズ）",
        "titleKeywords": "曲名のキーワード", "username": "ユーザー名",
        "time_period": "期間 (今日、今週)", "seek_amount": "数",
        "seek_direction": "前または後ろ", "seek_unit": "秒または分",
        "position_hours": "時間", "position_minutes": "分",
        "position_seconds": "秒",
            "speed": "速度（通常、1.5倍、2倍、速く）",
            "advance": "オンまたはオフ",
            "postplay": "続けて再生、または停止",
            "announce": "曲名を読み上げる、または読み上げない",
            "sleep_duration": "時間（5分、30秒、30分）"
    },
    "hi": {
        "photoAlbum": "फ़ोटो एल्बम का नाम",
        "song_query": "गाने का नाम",
        "song": "गाने का नाम", "musician": "कलाकार का नाम",
        "album": "एल्बम का नाम", "book": "ऑडियोबुक का नाम",
        "genre": "संगीत शैली", "decade": "दशक (80 का दशक)",
        "mood": "मूड (शांत, ऊर्जावान)", "playlist_target": "प्लेलिस्ट का नाम", "playlist": "प्लेलिस्ट का नाम",
        "podcast_name": "पॉडकास्ट का नाम",
        "title": "वीडियो या फिल्म का नाम", "channel": "चैनल का नाम",
        "station": "रेडियो स्टेशन का नाम", "series_name": "सीरीज़ का नाम", "episode_position": "स्थिति (अगला, नवीनतम)",
        "season_number": "सीज़न नंबर", "episode_number": "एपिसोड नंबर",
        "chapter_number": "अध्याय नंबर",
        "star_rating": "स्टार संख्या (1 से 5)",
        "direction": "क्रम (पहला, दूसरा)",
        "reminder_duration": "अवधि (5 मिनट, 30 सेकंड, आधा घंटा)",
        "reminder_time": "समय (शाम 7 बजे)",
        "media_type": "मीडिया प्रकार (म्यूज़िक, वीडियो)",
        "media_info_type": "जानकारी (शीर्षक, कलाकार, एल्बम)",
        "browse_category": "श्रेणी (कलाकार, एल्बम, फिल्में)",
        "query_type": "गाने या एल्बम", "query": "खोजने के लिए शब्द", "filter": "फ़िल्टर (रॉक, जैज़)",
        "titleKeywords": "गाने के नाम के शब्द",
        "username": "उपयोगकर्ता का नाम",
        "time_period": "समयावधि (आज, इस सप्ताह)",
        "seek_amount": "संख्या", "seek_direction": "आगे या पीछे",
        "seek_unit": "सेकंड या मिनट", "position_hours": "घंटे",
        "position_minutes": "मिनट", "position_seconds": "सेकंड",
            "speed": "गति (सामान्य, डेढ़, दोगुनी, तेज़)",
            "advance": "चालू या बंद",
            "postplay": "बजाते रहो या बंद करो",
            "announce": "गाने का नाम बताओ, या मत बताओ",
            "sleep_duration": "अवधि (5 मिनट, 30 सेकंड, आधा घंटा)"
    },
    "ar": {
        "photoAlbum": "اسم ألبوم الصور",
        "song_query": "عنوان الأغنية",
        "song": "اسم الأغنية", "musician": "اسم الفنان",
        "album": "عنوان الألبوم", "book": "عنوان الكتاب الصوتي",
        "genre": "النوع الموسيقي", "decade": "العقد (الثمانينيات)",
        "mood": "المزاج (هادئ، نشيط)",
        "playlist_target": "اسم قائمة التشغيل", "playlist": "اسم قائمة التشغيل", "podcast_name": "اسم البودكاست",
        "title": "عنوان الفيديو أو الفيلم", "channel": "اسم القناة",
        "station": "اسم محطة الراديو", "series_name": "اسم المسلسل", "episode_position": "الموضع (التالية، الأحدث)",
        "season_number": "رقم الموسم", "episode_number": "رقم الحلقة",
        "chapter_number": "رقم الفصل",
        "star_rating": "عدد النجوم (1 إلى 5)",
        "direction": "ترتيبي (الأول، الثاني)",
        "reminder_duration": "المدة (5 دقائق، 30 ثانية، نص ساعة)",
        "reminder_time": "الوقت (الساعة السابعة)",
        "media_type": "نوع الوسائط (موسيقى، فيديو)",
        "media_info_type": "المعلومة (العنوان، الفنان، الألبوم)",
        "browse_category": "الفئة (فنانون، ألبومات، أفلام)",
        "query_type": "أغانٍ أو ألبومات", "query": "نص البحث", "filter": "عامل التصفية (روك، جاز)",
        "titleKeywords": "كلمات من عنوان الأغنية",
        "username": "اسم المستخدم",
        "time_period": "الفترة (اليوم، هذا الأسبوع)",
        "seek_amount": "عدد", "seek_direction": "للأمام أو للخلف",
        "seek_unit": "ثوانٍ أو دقائق", "position_hours": "ساعات",
        "position_minutes": "دقائق", "position_seconds": "ثوانٍ",
            "speed": "السرعة (عادية، واحدة ونصف، مضاعفة، أسرع)",
            "advance": "تشغيل أو إيقاف",
            "postplay": "استمرار أو توقف",
            "announce": "الإعلان عن اسم الأغنية، أو عدم الإعلان",
            "sleep_duration": "المدة (5 دقائق، 30 ثانية، نصف ساعة)"
    },
}

SLOT_IN_SAMPLE_RE = re.compile(r"\{([A-Za-z_][A-Za-z0-9_]*)\}")


def load_models():
    """Return {locale: languageModel dict} for the 17 locales, sorted per LOCALE_ORDER."""
    models = {}
    for path in sorted(MODELS_DIR.glob("model_*.json")):
        locale = path.stem[len("model_"):]
        with open(path, encoding="utf-8") as fh:
            data = json.load(fh)
        models[locale] = data.get("interactionModel", data)["languageModel"]
    missing = [loc for loc in LOCALE_ORDER if loc not in models]
    if missing:
        sys.exit(f"ERROR: models missing for locales: {missing}")
    # Review fix (JF-512, confidence 85): the check was one-directional. A NEW locale
    # model file (pt-PT, es-AR, ...) otherwise slips every guard - both validators
    # pass on existing hints, the emitter walks LOCALE_ORDER, --check stays green -
    # and the doc silently omits a shipped locale while claiming completeness.
    unknown = sorted(loc for loc in models if loc not in LOCALE_ORDER)
    if unknown:
        sys.exit(
            f"ERROR: model files exist for locales not in LOCALE_ORDER: {unknown}. "
            "Add them to LOCALE_ORDER (and their slot hints) so the doc emits them."
        )
    return models


def validate_grouping(models):
    """Every intent of every model must map to exactly one group entry."""
    mapped = {}
    for heading, entries in GROUPS:
        for intent, _label, _builtin in entries:
            if intent in mapped:
                sys.exit(f"ERROR: intent {intent} listed in two groups")
            mapped[intent] = heading
    unmapped = set()
    present = set()
    for _locale, lm in models.items():
        for intent in lm["intents"]:
            present.add(intent["name"])
            if intent["name"] not in mapped:
                unmapped.add(intent["name"])
    if unmapped:
        sys.exit(
            "ERROR: intents present in models but missing from GROUPS "
            f"(add each to a group in scripts/generate_voice_reference.py): {sorted(unmapped)}"
        )
    # Review fix (JF-512, minor): the reverse direction was unenforced; an intent
    # removed from every model left a stale GROUPS entry rendering a phantom appendix
    # row. A GROUPS entry may only reference intents that exist somewhere.
    stale = sorted(name for name in mapped if name not in present)
    if stale:
        sys.exit(
            "ERROR: GROUPS lists intents no model carries anymore "
            f"(remove their entries): {stale}"
        )


def slots_in_samples(lm):
    """Set of slot names referenced by any sample of any intent in the model."""
    slots = set()
    for intent in lm["intents"]:
        for sample in intent.get("samples", []) or []:
            slots.update(SLOT_IN_SAMPLE_RE.findall(sample))
    return slots


def validate_slot_hints(models):
    """Every slot used in a locale must have a hint in that locale's language."""
    problems = []
    for locale, lm in models.items():
        lang = locale[:2]
        hints = SLOT_HINTS.get(lang)
        if hints is None:
            problems.append(f"{locale}: no SLOT_HINTS table for language '{lang}'")
            continue
        for slot in sorted(slots_in_samples(lm)):
            if slot not in hints:
                problems.append(f"{locale}: slot '{slot}' has no hint in SLOT_HINTS['{lang}']")
    if problems:
        sys.exit("ERROR: unmapped slots (add hints to SLOT_HINTS):\n  " + "\n  ".join(problems))


def render_sample(sample, hints):
    def repl(match):
        return f"<{hints[match.group(1)]}>"

    return SLOT_IN_SAMPLE_RE.sub(repl, sample)


def invocation_note(locale):
    name = invocation_name(locale)
    return (
        f'Default invocation name: **"{name}"**. A custom invocation name set in the '
        "plugin settings replaces this default in every locale."
    )


def oneshot_note(locale):
    lang = locale[:2]
    name = invocation_name(locale)
    example = ONESHOT_EXAMPLES.get(lang)
    if example:
        return (
            f"Any phrase can be used one-shot by prefixing the invocation name, "
            f"for example `{example}`. Samples that start with "
            f"`{INFINITIVE_MARKERS[lang]} ` are infinitive forms meant exactly "
            "for this one-shot use."
        )
    if lang in INFINITIVE_MARKERS:
        return (
            f"Any phrase can be used one-shot by addressing `{name}` directly. "
            f"Samples that start with `{INFINITIVE_MARKERS[lang]} ` are infinitive "
            "forms meant exactly for this one-shot use."
        )
    return (
        f"Any phrase can be used one-shot by saying Alexa, then the invocation "
        f"name `{name}`, then the phrase."
    )


def locale_section(locale, lm):
    lang = locale[:2]
    hints = SLOT_HINTS[lang]
    lines = []
    lines.append(section_heading(locale))
    lines.append("")
    lines.append(invocation_note(locale))
    lines.append("")
    lines.append(oneshot_note(locale))
    lines.append("")

    # Slot legend: only the slots this locale's phrases actually use.
    used_slots = sorted(slots_in_samples(lm))
    lines.append("Placeholder legend:")
    lines.append("")
    lines.append("| Placeholder in the phrases | Model slot |")
    lines.append("| --- | --- |")
    for slot in used_slots:
        lines.append(f"| `<{hints[slot]}>` | `{{{slot}}}` |")
    lines.append("")

    intents_by_name = {i["name"]: i for i in lm["intents"]}
    total_samples = sum(len(i.get("samples", []) or []) for i in lm["intents"])
    lines.append(
        f"Complete phrase list ({total_samples} phrases across "
        f"{len(lm['intents'])} commands):"
    )
    lines.append("")

    for heading, entries in GROUPS:
        present = [(n, lbl, b) for (n, lbl, b) in entries if n in intents_by_name]
        if not present:
            continue
        lines.append(f"#### {heading}")
        lines.append("")
        builtin_without_samples = []
        for intent_name, label, is_builtin in present:
            samples = intents_by_name[intent_name].get("samples", []) or []
            if is_builtin and not samples:
                builtin_without_samples.append(label)
                continue
            lines.append(f"**{label}**")
            lines.append("")
            for sample in samples:
                lines.append(f"- `{render_sample(sample, hints)}`")
            lines.append("")
        if builtin_without_samples:
            lines.append(
                "**Built-in commands, no custom phrases in this language** "
                f"({', '.join(builtin_without_samples)}): Alexa understands these "
                "natively; say them the usual way."
            )
            lines.append("")
    return "\n".join(lines)


def language_index():
    lines = ["### Language index", ""]
    by_language = {}
    for locale in LOCALE_ORDER:
        by_language.setdefault(LANGUAGE_NAMES[locale[:2]], []).append(locale)
    for language in sorted(by_language):
        links = ", ".join(
            f"[{loc}](#{loc.lower()})" for loc in by_language[language]
        )
        lines.append(f"- **{language}**: {links}")
    lines.append("")
    return "\n".join(lines)


def appendix():
    lines = [
        "## Appendix: labels and intent names (for maintainers)",
        "",
        "The body above is user-facing and never names intents or handlers. "
        "This table maps every group heading and command label back to the "
        "intent name in the interaction models.",
        "",
        "| Group | Command label | Intent name |",
        "| --- | --- | --- |",
    ]
    for heading, entries in GROUPS:
        for intent_name, label, _builtin in entries:
            lines.append(f"| {heading} | {label} | `{intent_name}` |")
    lines.append("")
    lines.append(
        "Invocation-name defaults live in `Jellyfin.Plugin.AlexaSkill/Config.cs` "
        "(`Config.LocaleInvocationNames` for it-IT, `Config.InvocationName` "
        "otherwise); a per-user custom name overrides them everywhere via "
        "`Config.EffectiveInvocationName`."
    )
    lines.append("")
    return "\n".join(lines)


def generate(models):
    parts = []
    parts.append("<!-- Generated by scripts/generate_voice_reference.py. DO NOT EDIT BY HAND. -->")
    parts.append("# Voice Commands by Locale")
    parts.append("")
    parts.append(
        "Every voice phrase the skill understands, in all 17 supported locales, "
        "generated directly from the interaction models so it can never go stale "
        "(the hand-maintained [VOICE_COMMANDS.md](../VOICE_COMMANDS.md) went "
        "stale twice). Regenerate after any model change:"
    )
    parts.append("")
    parts.append("```bash")
    parts.append("python3 scripts/generate_voice_reference.py            # rewrite this doc")
    parts.append("python3 scripts/generate_voice_reference.py --check   # exit 1 if stale")
    parts.append("```")
    parts.append("")
    parts.append(
        "Source of truth: `Jellyfin.Plugin.AlexaSkill/Alexa/InteractionModel/"
        "model_<locale>.json`. Phrases are listed exactly as the models carry "
        "them; slot placeholders are rendered as readable hints explained in "
        "each locale's legend."
    )
    parts.append("")
    parts.append(
        "Invocation names: the skill answers to **\"mia collezione\"** in Italian "
        f"and **\"{DEFAULT_INVOCATION_NAME}\"** everywhere else. {CONFIG_CITATION}; "
        "a custom name set in the plugin settings replaces the default in all "
        "locales."
    )
    parts.append("")
    parts.append(language_index())
    for locale in LOCALE_ORDER:
        parts.append(locale_section(locale, models[locale]))
    parts.append(appendix())
    return "\n".join(parts).rstrip("\n") + "\n"


SECTION_RE = re.compile(r'^### <a id="([a-z]{2}-[a-z]{2})"></a>', re.MULTILINE)


def invocation_name(locale: str) -> str:
    return LOCALE_INVOCATION_NAMES.get(locale, DEFAULT_INVOCATION_NAME)


# Regional display names for VOICE_COMMANDS.md section headings (the hand table
# carried them; the base-language LANGUAGE_NAMES map alone would collapse
# "English - Australia (en-AU)" to "English (en-AU)" across 11 locales).
LOCALE_DISPLAY_NAMES = {
    "en-AU": "English - Australia", "en-CA": "English - Canada",
    "en-GB": "English - UK", "en-IN": "English - India", "en-US": "English - US",
    "es-MX": "Spanish - Mexico", "es-US": "Spanish - US",
    "fr-CA": "French - Canada", "pt-BR": "Portuguese - Brazil",
    "zh-CN": "Chinese", "ar-SA": "Arabic",
}

def section_heading(locale: str) -> str:
    display = LOCALE_DISPLAY_NAMES.get(locale, LANGUAGE_NAMES[locale.split("-")[0]])
    return f'### <a id="{locale.lower()}"></a>{display} ({locale})'


# Slot-name regex: reuse the existing SLOT_IN_SAMPLE_RE (allows digits) so a
# digit-bearing slot never misclassifies its samples as static in the
# selection signature.


def select_quick_ref_samples(samples, cap):
    """Deterministic curation: the first sample of each distinct slot SIGNATURE
    (the ordered slot names a sample carries, 'static' for slotless forms)
    before repeats, capped, then filled with the next unused samples in model
    order. Model order alone correlates with authoring order, not usefulness:
    en-US FindSong's first six are all static openers and the slotted working
    forms never showed (JF-548 review)."""
    picked, seen = [], set()
    for sample in samples:
        sig = tuple(SLOT_IN_SAMPLE_RE.findall(sample)) or ("static",)
        if sig in seen:
            continue
        seen.add(sig)
        picked.append(sample)
        if len(picked) == cap:
            return picked
    for sample in samples:
        if sample not in picked:
            picked.append(sample)
            if len(picked) == cap:
                break
    return picked


def intent_display_title(intent_name: str) -> str:
    """AddToQueueIntent -> 'Add To Queue' (the table's row-title convention; the
    validate_interaction_models.py Phase 6 lint maps it back with the exact
    reverse)."""
    base = intent_name[:-6] if intent_name.endswith("Intent") else intent_name
    words = re.findall(r"[A-Z][a-z0-9]*", base)
    return " ".join(w.capitalize() for w in words)


def generate_table_sections(models) -> str:
    """The VOICE_COMMANDS.md locale sections, one per locale in locale-code
    order (the file's existing convention), rows alphabetical by title,
    samples capped at VOICE_COMMANDS_MAX_SAMPLES in model order."""
    sections = []
    for locale in sorted(models):
        lm = models[locale]
        rows = []
        for intent in lm["intents"]:
            name = intent["name"]
            if name.startswith("AMAZON.") or not intent.get("samples"):
                continue
            title = intent_display_title(name)
            samples = select_quick_ref_samples(intent["samples"], VOICE_COMMANDS_MAX_SAMPLES)
            cell = " · ".join(f"`{sample}`" for sample in samples)
            rows.append((title, f"| {title} | {cell} |"))
        rows.sort(key=lambda r: r[0].lower())
        body = "\n".join(row for _, row in rows)
        sections.append(
            f"{section_heading(locale)}\n\n"
            f'Invocation name: **"{invocation_name(locale)}"**\n\n'
            "| Intent | Utterances |\n"
            "|--------|------------|\n"
            f"{body}"
        )
    return "\n\n".join(sections) + "\n"


def generate_table(models) -> str:
    """Full VOICE_COMMANDS.md content: the hand-maintained prose above the first
    locale section, then the emitted sections."""
    if not TABLE_PATH.exists():
        raise SystemExit(
            f"{TABLE_PATH} does not exist; the hand-maintained prose above the "
            "locale sections cannot be regenerated - restore the file from git "
            "and re-run"
        )
    current = TABLE_PATH.read_text(encoding="utf-8")
    # The splice point must be an EXACT emitted heading line, not just any
    # locale-shaped anchor: a quick-jump anchor a maintainer adds to the hand
    # prose must not silently truncate everything above the real first section.
    first = None
    for locale in sorted(LOCALE_ORDER):
        heading = section_heading(locale)
        pos = current.find(heading + "\n")
        if pos != -1 and (first is None or pos < first[0]):
            first = (pos, heading)
    if first is None:
        raise SystemExit(
            f"{TABLE_PATH} has no emitted locale section heading to emit below; "
            "the layout is unrecognised (check mode: nothing was written)"
        )
    header = current[: first[0]].rstrip("\n") + "\n\n"
    return header + generate_table_sections(models)


def main():
    parser = argparse.ArgumentParser(description=(__doc__ or "Generate the voice command reference.").splitlines()[0])
    parser.add_argument(
        "--check",
        action="store_true",
        help="do not write; exit 1 if docs/VOICE_COMMANDS_BY_LOCALE.md or VOICE_COMMANDS.md differs from the models",
    )
    args = parser.parse_args()

    models = load_models()
    validate_grouping(models)
    validate_slot_hints(models)
    content = generate(models)

    stale = []
    missing = []
    if args.check:
        for path, expected in ((OUT_PATH, content),):
            if not path.exists():
                missing.append(path)
            elif path.read_text(encoding="utf-8") != expected:
                stale.append(path)
        if TABLE_PATH.exists():
            if TABLE_PATH.read_text(encoding="utf-8") != generate_table(models):
                stale.append(TABLE_PATH)
        else:
            missing.append(TABLE_PATH)
        for path in missing:
            if path == TABLE_PATH:
                print(
                    f"MISSING: {path}; restore it from git (the hand-maintained "
                    "prose above the locale sections cannot be regenerated) and "
                    "re-run the generator"
                )
            else:
                print(
                    f"MISSING: {path} does not exist; run the generator"
                )
        if stale:
            for path in stale:
                print(
                    f"STALE: {path} differs from what the current models generate; "
                    "run scripts/generate_voice_reference.py and commit the result"
                )
        if missing or stale:
            return 1
        print(f"OK: {OUT_PATH} and {TABLE_PATH} match the current models")
        return 0

    table = generate_table(models)
    OUT_PATH.parent.mkdir(parents=True, exist_ok=True)
    OUT_PATH.write_text(content, encoding="utf-8")
    TABLE_PATH.write_text(table, encoding="utf-8")
    total = sum(
        len(i.get("samples", []) or []) for lm in models.values() for i in lm["intents"]
    )
    print(
        f"Wrote {OUT_PATH} ({len(content.splitlines())} lines, {total} phrases) "
        f"and {TABLE_PATH} ({len(table.splitlines())} lines)"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
