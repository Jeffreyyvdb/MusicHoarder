# Store declarations

What MusicHoarder has told the app stores about itself, and why. The stores hold these answers in
their consoles, where nobody sees them while writing code, so they are recorded here. They describe
the code: a feature that changes what the app collects, shows or lets people do can make one of
them false. A false declaration is grounds for rejection or removal.

**Before merging a change, check the table under [When a change touches the declarations](#when-a-change-touches-the-declarations).**
If the change affects a declaration, update the console and this file in the same change.

| Path | What |
| --- | --- |
| `play/data-safety.csv` | Google Play's Data safety form as an export. Play Console → App content → Data safety → Import from CSV restores it. |
| `play/short-description.txt`, `play/full-description.txt` | The default store listing text. |
| `apple/*.txt` | The App Store listing, one file per field in App Store Connect, and the notes for App Review. Not submitted yet. |
| `demo-library.md` | What music the demo and the screenshots may show, a proposed set, and how to swap it. |

The listing images (512 px icon, 1024×500 feature graphic, four 1440×2560 phone screenshots) are
not in the repository. They were captured from the demo account on musichoarder.app in a headless
Chromium phone viewport (360×640 at device scale 4, Roboto injected because Android's `system-ui`
is Roboto, cover `?size=` raised to 1600 so covers are not upscaled thumbnails). The icon is
`frontend/static/icon-maskable-512.png`. A feature graphic needs large phone mockups that bleed off
the edge: small ones make every line of text a few pixels tall.

## Google Play (`com.musichoarder.app`)

Recorded 2026-11-14, when the app was first set up in Play Console.

### Account and distribution

- **Trader status: non-trader.** The developer account earns no money from the app. Switch to
  trader *before* any income (a paid tier, in-app purchases, ads). As a trader, Play shows a
  verified address, phone number and email to everyone in the EU, so set up a business address
  first.
- **Release track:** `release.yml` uploads every release's App Bundle to the track named by the
  `ANDROID_PLAY_TRACK` repo variable, now `alpha` (closed testing), so closed-test testers get
  every release.
- **Production access** needs a closed test with at least 12 testers opted in for 14 days in a row
  (a rule for new personal developer accounts). Testers come from a Google Group.
- **Pre-launch reports** are not generated for internal-track uploads; closed testing produces them.

### App content

**Privacy policy:** `https://musichoarder.app/privacy`. It covers the website, the phone app and
self-hosted instances.

**Sign-in details** (Play's reviewers use these for every review, so the demo must keep working):
restricted, one set named "Demo account (no password)", with no username or password, and these
instructions: enter `musichoarder.app` on the first screen, tap Continue, tap **Try the demo**. The
demo is read-only and shared.

**Ads:** none.

**Advertising ID:** the app does not use it. No dependency declares
`com.google.android.gms.permission.AD_ID` (there is no Play services or ads SDK).
Play refuses every upload from an app targeting API 33+ until this form is answered.

**Local network ("Nearby devices"):** from Android 17 the app asks for `ACCESS_LOCAL_NETWORK`,
only when the server the user chose has an address on their own network (`LocalNetwork.java`).
It reaches that one server and nothing else on the network, and collects nothing through it, so
Data safety and the privacy page are unchanged.

**Content rating** (IARC questionnaire, category *All other app types*). The app ships no media of
its own, but it streams a library, lyrics and music videos, and Play counts that as the app's
catalogue. So the questionnaire answers for what a music library can contain:

| Topic | Answers | Why |
| --- | --- | --- |
| Downloaded with the app | no rated content | The package is code, an icon and the connect page. |
| User content sharing | users interact: yes; primary source: no; public nudity or violence: no; block, report, moderation: no; **limited to invited friends: yes** | Chats and share links. Accounts exist only through an admin's email-bound invite. |
| Online content | yes | Music, covers, lyrics and videos come from the server. |
| Violence | can contain; not the purpose; shown visually: yes; **gory: no**; not limited to cartoon violence; in text or speech: yes | Lyrics and live-action music videos. |
| Sexuality | can contain; not the purpose; shown visually: yes; **nudity: no; pornographic: no**; in text or speech: yes | Suggestive music videos and lyrics. |
| Language | everything yes (mild, moderate, discriminatory, sexual expletives); not the focus | Uncensored lyrics. |
| Controlled substances | can contain; not the focus; shown visually: yes; in text or speech: yes | Lyrics and videos. |
| Age-restricted products, location sharing, digital purchases, cash or crypto rewards, browser, news or educational | no | |

"No gore" and "no nudity" rest on one fact: music videos are fetched from YouTube **without
cookies**, so videos behind YouTube's sign-in age gate cannot be downloaded. If the video fetcher
ever signs in, both answers become yes and the rating goes to 18+.

Result: ESRB Teen, PEGI Parental guidance, USK 12, IARC 12+, ClassInd 16+. (Answering yes to gore,
nudity or pornography gives 18+ everywhere and ESRB *Adults Only*.)

**Target audience:** 18 and over. Nothing under 13, which would bring in the Families policy.

**Data safety** (`play/data-safety.csv`). Everything is *collected* (stored on the server). Nothing
is *shared*: Resend (sign-in emails) and Cloudflare are service providers, and Umami is self-hosted.

The Looping problem reporter (`frontend/src/lib/looping.svelte.ts`) is not declared, on purpose: it
loads only on a device holding a reporter key, which only the maintainer and their testers are
given, so it never collects anything from a user of the app. It sends a report (screenshot,
console errors, network calls, the account id) only when that person files one, to the maintainer's
self-hosted inbox. If keys are ever handed to users, it becomes Diagnostics and needs declaring.

The Home Screen widgets change no answer: they keep the last track, the "Last played" shelf and
their covers on the device only, nothing of it leaves the phone, and it is wiped on sign-out and
on a change of server.

Offline copies (iPhone only) change no answer: the songs the user picks are copied
from their own server to their own phone, and nothing new is sent or stored on the server.

Server telemetry changes no answer either: the instance's logs, request traces and metrics are
stored for seven days in a Loki, Tempo and Prometheus that run on the same host, and the logs also
stay in the host's system journal until newer logs push them out (a few months at the current
volume). None of it goes to a third party. It adds no data the server did not already log: account
ids, sign-in email addresses, request paths, user agents and client IP addresses, with sign-in,
invite and share tokens removed from traces. The table below does not list IP addresses or user
agents; whether server logs make them a declared data type is an open question.

| Data type | Required? | Purposes | Comes from |
| --- | --- | --- | --- |
| Name | optional | app functionality, account management | the account; shown in Chats |
| Email address | required | app functionality, account management | sign-in links, invites |
| User IDs | required | app functionality, account management | the account id |
| Other in-app messages | optional | app functionality | Chats |
| App interactions | required | app functionality, analytics, personalisation | plays, skips and likes (radio ranks on plays and likes), Umami page views and button presses |
| Other user-generated content | optional | app functionality | playlists |
| Diagnostics | required | analytics | Umami performance timings |
| Device or other IDs | required | app functionality | playback sync's per-device id (`mh:device-id`) |

Also declared: encrypted in transit; account creation by *username and other authentication*
(email link or passkey, and a password if the person sets one); users can request deletion of the whole account or of
part of their data, in the app (Settings → Account, whole account only) or at
`https://musichoarder.app/delete-account`. A person can also download their data themselves in
Settings → Account; Play asks nothing about that. The CSV import rejects
`PSL_HAS_OUTSIDE_APP_ACCOUNTS` for an app that creates accounts in the app, so leave it blank.

**Financial features, health, government:** none.

### Store settings and listing

- **Category:** Music & audio. **Tags:** Lyrics, Music & audio, Video player. There is no "music
  player" tag. "Radio" means internet radio stations on Play, which is not what the app's radio is.
- **Contact:** a project email (public), website `https://musichoarder.app`, no phone number.
- **AI asset declaration:** don't label. The images are real screenshots, the repo's icon and an
  HTML layout of both.
- **The listing must say a server is needed** and point to the demo, and say that the app sells no
  music and comes with none. Until December 2026 it also said that the app streams nothing and only
  plays files the user owns. That stopped being true for members when they could play catalog songs
  the library does not have, whose audio their server finds on YouTube. The Android app offers what
  the web app does, so the listing says it. Paste the new text into Play Console before that release
  reaches the track. Play may object to such an app; the content rating answers stay, because these
  songs are audio only.

## When a change touches the declarations

| If a change… | Update |
| --- | --- |
| stores a new kind of personal data, or sends one to a new third party (an analytics or crash SDK, a new email or AI provider receiving user data) | Data safety (and `play/data-safety.csv`), the privacy page, Apple's App Privacy |
| adds a way for people to post or exchange content (comments, public profiles, image uploads in Chats) | Content rating "User content sharing"; Apple requires filtering, reporting and blocking for this, so leave it out of the iOS app until it has them (`ios-limits.ts`) |
| adds a way to get music or video from another service | `ios-limits.ts`: the iOS app must not offer it |
| adds to or removes from what the iOS app leaves out | `apple/description.txt`, `apple/review-notes.txt`, Apple's App Privacy |
| adds blocking, reporting or moderation to Chats | Content rating: answer yes |
| makes the video fetcher sign in to YouTube, or adds any other media source | Content rating (gore and nudity answers), probably 18+ |
| adds purchases, subscriptions, ads or any income | Trader status, Ads, Financial features, Data safety (purchase history, payment info) |
| asks for a new Android permission (location, contacts, microphone, files) | Data safety, the privacy page |
| changes how sign-in works (passwords, OAuth sign-in, Sign in with Google or Apple) | Data safety account-creation method, Play sign-in details, Apple's review notes |
| breaks or restricts the demo account or "Try the demo" | Play sign-in details and Apple's review notes, **before** the next review |
| changes what a deletion erases or keeps, deletes accounts without an administrator, or changes how to ask for it | the `/delete-account` page and `apple/review-notes.txt` (both describe a deletion an administrator carries out within 30 days) |
| changes the rules for an account | the `/terms` page, which is a draft until the maintainer has checked it |
| changes what the demo library contains | `demo-library.md`; Content rating, if it adds content the answers above do not cover |

## Apple App Store (later)

Apple has not been submitted to yet (only TestFlight; see `../README.md`). The text for the first
submission is in `apple/`. Most answers carry over from Play, except where the iOS app differs.
`frontend/src/lib/native/ios-limits.ts` decides what it leaves out, by platform only. **Never make
that depend on the account, the demo or the review period:** hiding features from App Review can get
the app removed.

- **App Privacy ("nutrition label").** Same data as Data safety, without the in-app messages: the
  iOS app has no Chats. Apple's names differ: Contact Info (name, email), Identifiers (user ID,
  device ID), User Content (other user content: playlists), Usage Data (product interaction),
  Diagnostics (performance data). All *linked to the user*, none *used for tracking*, so no App
  Tracking Transparency prompt is needed.
- **Notifications.** The iPhone app asks for notification permission from a switch in Settings →
  Preferences, never at launch, and registers with Apple's push service. Its device token is stored
  on the server the user chose, beside their account, and deleted on sign-out or when they turn
  notifications off; it goes to no third party other than Apple, which issued it. That is the
  "device ID" already listed under Identifiers. Notifications carry new releases and, for
  administrators, account deletion requests. Nothing is promotional (guideline 4.5.4), and the app
  works the same without them. Chat messages are sent to browsers only. The Android app does not
  register for push and asks for no notification permission of its own.
- **Age rating.** Answer as on Play: frequent or intense profanity, mature or suggestive themes,
  drug references and realistic violence in the streamed catalogue; no unrestricted web access.
  Expect a high rating (16+ or 18+ under Apple's tiers). There is no chat in the iOS app. Share
  links and libraries shared with invited people remain, so read the current wording of the
  user-generated content question before answering it.
- **User-generated content (1.2).** Chats has no filter, report or block, so the iOS app leaves it
  out. Bring it back only with all three.
- **Music from other services (5.2.3).** The iOS app offers no way to get music or video from other
  services. It plays the library and keeps offline copies of it. This lowers the risk and does not
  remove it: the server can still download music, and its web app offers that in a browser. The
  review notes say so.
- **Music in the demo and the screenshots (5.2).** Only what `demo-library.md` allows.
- **Account deletion (5.1.1(v)).** Settings → Account → "Delete account…" records a request on the
  server. An administrator carries it out within 30 days and the server sends an email to confirm
  it. The app removes its offline songs when it next connects, also when its sign-in has run out by
  then. Personal data is erased; stored music files and a nameless record of the
  library's songs stay (see `/delete-account`). App Review cannot see it in the demo, so the review notes need a member account.
- **Minimum functionality (4.2).** A web view around a website is a common rejection. The review
  notes name the native parts: the `AVQueuePlayer` that keeps playing on the lock screen, offline
  listening and the Home Screen widgets.

### Before submitting

1. The iOS changes are deployed. The app loads the deployed pages.
2. The demo library holds only music that `demo-library.md` allows. The review notes say so.
3. A member account exists for App Review, with a password. Enter it in App Store Connect's sign-in
   information, never in this repository. Give it no library of other people's music.
4. Everything the review notes describe has been tried on an iPhone with the build being submitted.
5. The screenshots show the iOS app and the demo's music. The app also runs on iPad, so App Store
   Connect asks for iPad screenshots too.
