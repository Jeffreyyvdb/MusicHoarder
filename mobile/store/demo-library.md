# Demo library

The demo account on the hosted server is open to everyone, so its music is played in public. So are
the covers and lyrics, and the store screenshots show them too. **The demo library, and any store
screenshot, may hold only music whose licence allows that.** Check it before each store review.

## Proposed music

Four albums keep the demo's variety: songs with synced lyrics, piano, and instrumental electronic
music. Checked on 2026-12-23.

| Album | Licence | Source |
| --- | --- | --- |
| Josh Woodward, *The Wake* (2012), the 13 songs with vocals | CC BY | [Free Music Archive](https://freemusicarchive.org/music/Josh_Woodward/The_Wake_1790/) |
| Josh Woodward, *Addressed to the Stars* (2016) | CC BY | [Free Music Archive](https://freemusicarchive.org/music/Josh_Woodward/Addressed_to_the_Stars_1995), [Internet Archive](https://archive.org/details/jamendo-158415) |
| Kimiko Ishizaka, *Open Goldberg Variations* (2012), 31 tracks in 24-bit FLAC | CC0 1.0 | [Internet Archive](https://archive.org/details/OpenGoldbergVariations) |
| Komiku, *Poupi's incredible adventures !* | CC0 | [Internet Archive](https://archive.org/details/Komiku-Poupis_incredible_adventures) |

**Lyrics.** LRCLIB had synced lyrics for the three Josh Woodward songs tried ("Hollow Grove", "Crazy
Glue" and "Release"). The other songs were not tried.

**Covers.** No source states a separate licence for the cover art. Use the cover inside an item that
carries the licence, ask the artist, or make your own.

**Credit.** CC BY requires it, and the app has no place that shows it yet. Josh Woodward
[asks for](https://www.joshwoodward.com/faq) `Music - "SONG TITLE" by Josh Woodward. Free download:
https://www.joshwoodward.com/`, visible where the music is used. Add it before the swap, for example
on the page the demo starts from. CC0 needs no credit.

## Swapping it

1. Download the albums, and save each source page with the licence it showed.
2. Arrange the files as `<artist>/<album>/<file>`, tagged, with the cover embedded or beside them as
   `cover.jpg`. The first folder becomes the album artist.
3. Back up the database. Replace the contents of the demo media directory.
4. Delete the demo account's songs: the rows in `Songs` whose `OwnerUserId` is
   `WellKnownUsers.DemoId`, and no others. The seeder does nothing while healthy ones exist.
5. Restart the API. `DemoSeederHostedService` reads the directory and looks lyrics up on LRCLIB.
6. Open the demo. Check the albums, covers, lyrics and playback, then retake the store screenshots.
