import type { ProsePage } from './types';

const REPO_URL = 'https://github.com/Jeffreyyvdb/MusicHoarder';

export const aboutPage: ProsePage = {
  path: '/about',
  title: 'About MusicHoarder',
  description:
    'MusicHoarder is a free, MIT-licensed, self-hosted app that fingerprints, identifies, enriches and reorganizes a messy music library into clean files on your own disk — and then plays it, on your phone and your desktop.',
  updated: '2026-12-26',
  sections: [
    {
      heading: 'What MusicHoarder is',
      blocks: [
        {
          kind: 'paragraph',
          text: 'MusicHoarder is an open-source application that turns a folder of badly named, half-tagged audio files into a clean, consistently tagged music library. You point it at a source folder and a destination folder. It fingerprints every track with Chromaprint/AcoustID, so a file called "track03 (1).mp3" is identified by how it sounds rather than by what it is called, asks several metadata providers who agrees on the answer, grades the result, and writes a tidy copy to the destination as plain files: Artist / Year - Album / NN - Track.'
        },
        {
          kind: 'paragraph',
          text: 'The source folder is never modified. MusicHoarder only reads it and writes new copies elsewhere, so a bad match costs you a rebuild and never your originals. Matches the pipeline is not confident about are not guessed into your library — they land in a human review Inbox where you approve, correct or reject them.'
        },
        {
          kind: 'paragraph',
          text: 'Once the library is clean, MusicHoarder is also the app you listen in: a music player in the style of Apple Music, with a full-screen Now Playing, time-synced lyrics, music videos, likes and play history, and a radio that keeps going when the queue runs out. It is built to feel native on a phone: add it to the iPhone Home Screen, or use the MusicHoarder app for iPhone and Android, which wraps the same pages around a native player that keeps going on a locked phone. You can share an album with a link, or invite people to their own listen-only account over whatever you choose to share.'
        }
      ]
    },
    {
      heading: 'How it works',
      blocks: [
        {
          kind: 'list',
          items: [
            'Scan: the source directory is indexed, and rescanned on a timer so files copied onto the share are picked up without a manual step.',
            'Fingerprint: each track gets a Chromaprint acoustic fingerprint plus an exact duration.',
            'Enrich: AcoustID, MusicBrainz, Spotify, Deezer, Apple Music and community trackers are queried in parallel, and a consensus is computed across whichever providers you enabled.',
            'Grade: an LLM scores the proposed match against the file it came from, so a confident-looking wrong answer still gets flagged.',
            'Dedupe: duplicates are detected by fingerprint, and the highest-quality copy wins.',
            'Build: a clean, correctly tagged copy is written to the destination folder, with cover art and synced lyrics where they are available.'
          ]
        },
        {
          kind: 'paragraph',
          text: 'Everything runs on your hardware. There is no MusicHoarder cloud, no account to buy and no upload step — the only things that leave your machine are metadata lookups against the public music databases listed above.'
        }
      ]
    },
    {
      heading: 'Who builds it',
      blocks: [
        {
          kind: 'paragraph',
          text: 'MusicHoarder is built and maintained by Jeffrey van den Brink as an open-source side project, in public, under the MIT license. Every line of the API, the web frontend, the Android client and the deployment configuration is in the public repository. Releases are cut automatically from Conventional Commits, and the GitHub Releases page is the canonical changelog.'
        },
        {
          kind: 'paragraph',
          text: 'This site, musichoarder.app, is the project home page. It also hosts a read-only demo account so you can see what an invited member gets — the player, the albums, Discover and the Inbox — before you install anything.'
        },
        {
          kind: 'links',
          items: [
            { label: 'Source code on GitHub', href: REPO_URL, note: 'MIT licensed, issues open' },
            { label: 'Releases and changelog', href: `${REPO_URL}/releases` },
            {
              label: 'Self-hosting quickstart',
              href: `${REPO_URL}#readme`,
              note: 'Docker Compose, no repo clone needed'
            },
            { label: 'Machine-readable pricing', href: '/pricing.md', note: 'it is free' }
          ]
        }
      ]
    },
    {
      heading: 'Cost and licensing',
      blocks: [
        {
          kind: 'paragraph',
          text: 'MusicHoarder costs nothing. There is no paid tier, no hosted plan and no "contact sales" wall, and there is no plan to add one — it operates on your audio files, which is exactly the kind of data that should stay on your own infrastructure. The software is MIT licensed, so you may use, modify and redistribute it commercially. Some providers it talks to have their own free-tier terms: AcoustID and Spotify need your own API credentials, and MusicBrainz is rate limited.'
        }
      ]
    }
  ]
};

export const contactPage: ProsePage = {
  path: '/contact',
  title: 'Contact MusicHoarder',
  description:
    'How to reach the MusicHoarder project: GitHub issues for bugs and features, private security advisories for vulnerabilities, and pull requests for contributions.',
  updated: '2026-11-14',
  sections: [
    {
      heading: 'Where to reach us',
      blocks: [
        {
          kind: 'paragraph',
          text: 'MusicHoarder is an open-source project rather than a company, so every support channel is public and lives on GitHub. There is no sales team and no support contract — but issues are read, and a reproducible bug report is the fastest way to get something fixed.'
        },
        {
          kind: 'links',
          items: [
            {
              label: 'Report a bug or request a feature',
              href: `${REPO_URL}/issues`,
              note: 'the main channel; include your version, logs and steps to reproduce'
            },
            {
              label: 'Report a security vulnerability',
              href: `${REPO_URL}/security`,
              note: 'private advisory — please do not use a public issue'
            },
            {
              label: 'Delete your account or data',
              href: '/delete-account',
              note: 'in your account settings or by email — no public issue needed'
            },
            {
              label: 'Contribute a change',
              href: `${REPO_URL}/pulls`,
              note: 'pull requests welcome; see CONTRIBUTING.md in the repository'
            },
            {
              label: 'Maintainer',
              href: 'https://github.com/Jeffreyyvdb',
              note: 'Jeffrey van den Brink'
            }
          ]
        }
      ]
    },
    {
      heading: 'Before you open an issue',
      blocks: [
        {
          kind: 'paragraph',
          text: 'MusicHoarder is self-hosted, which means most problems are reproducible only with a little context from your deployment. Including the following turns a report into a fix instead of a conversation:'
        },
        {
          kind: 'list',
          items: [
            'The release version you are running, from the footer of your instance or the Releases page.',
            'How you deployed: Docker Compose, a build from source, or the Aspire dev stack.',
            'What you expected to happen and what happened instead, with the relevant API or container logs.',
            'For a matching problem: the file involved, the provider verdicts shown in the Inbox, and whether fpcalc and an AcoustID key are configured.'
          ]
        },
        {
          kind: 'paragraph',
          text: 'Please do not include secrets in an issue. API keys, database passwords and magic-link URLs are all worth redacting before you paste a log.'
        }
      ]
    },
    {
      heading: 'Response times',
      blocks: [
        {
          kind: 'paragraph',
          text: 'This is a side project maintained in spare time, so support is best effort. Security reports get priority and usually receive an initial response within a few days. Bug reports and feature requests are triaged in the open on the issue tracker, and there is no private queue that jumps ahead of it.'
        }
      ]
    }
  ]
};

export const privacyPage: ProsePage = {
  path: '/privacy',
  title: 'Privacy at MusicHoarder',
  description:
    'What musichoarder.app collects from visitors and stores for an invited account, and what a self-hosted MusicHoarder instance does with your music, metadata and credentials.',
  updated: '2026-12-26',
  sections: [
    {
      heading: 'The short version',
      blocks: [
        {
          kind: 'paragraph',
          text: 'MusicHoarder does not sell data, does not run advertising, and has no third-party trackers beyond the self-hosted analytics described below. If you run MusicHoarder yourself, your music stays on your own hardware. If you were invited to an account on musichoarder.app, your library is stored on the maintainer’s server, and the section about accounts below says what is kept there. There is no public sign-up, and visiting this site creates no account.'
        }
      ]
    },
    {
      heading: 'This website (musichoarder.app)',
      blocks: [
        {
          kind: 'paragraph',
          text: 'This site is the project home page, a read-only demo and the app for people who were invited to an account. For every visitor it processes the following:'
        },
        {
          kind: 'list',
          items: [
            'Analytics: a self-hosted Umami instance (umami.jeffreyyvdb.com), operated by the maintainer rather than by an advertising company. It records which pages are opened, which buttons and features are used and whether they worked, basic performance timings and page errors, with the kind of visitor (administrator, member, demo or signed out) but no account, name or email address. Search text and the names of pages you open are not sent; on a shared-song page, which shared song or album was opened and played is. It also includes a session recorder with a five-minute cap so UI problems can be diagnosed: it records the screen, but not what you type, your chats, the account and people pages, or pages with secret URLs (share, invite and sign-in links). Umami does not use tracking cookies and does not build cross-site profiles. If your browser sends a Global Privacy Control (GPC) or Do Not Track (DNT) signal, analytics and session recording stay off by default unless you turn them on. You can turn all of it off or on with the switch at the bottom of this page.',
            'Session cookie: starting the demo or signing in sets a single first-party cookie named mh_session, which identifies your session and nothing else. It is removed when you sign out and expires on its own. If you sign in to a second account in the same browser, a cookie named mh_session_alts remembers the other sign-ins so that you can switch between them.',
            'Server and edge logs: the site is served through Cloudflare, so requests carry the usual technical data — IP address, user agent, requested path — which is used for delivery, abuse prevention and debugging. Request traces of the app itself, and a searchable copy of its server logs, are kept for seven days. The server logs themselves are kept until newer logs push them out, which at the current volume takes a few months. Sign-in, invite and share tokens are removed from traces before they are stored. If a sign-in email cannot be sent, the log can name the address it was for.',
            'Email: an address you enter to ask for a sign-in link is passed to Resend, which delivers the email. The demo does not need one.'
          ]
        },
        {
          kind: 'paragraph',
          text: 'The demo account is read-only and shared: anything you type into it may be visible to other people trying the demo, and it is reset from a fixed seed. Do not put personal information into it.'
        }
      ]
    },
    {
      heading: 'An account on musichoarder.app',
      blocks: [
        {
          kind: 'paragraph',
          text: 'An account exists only if an administrator invited you. The maintainer runs the server and can technically reach everything on it. For your account it stores:'
        },
        {
          kind: 'list',
          items: [
            'Who you are: your email address, your name, your sessions with their IP address and the browser or device they belong to, your passkeys, and a hash of your password if you set one.',
            'Your library: the songs in it, the audio files you ask for, your playlists, and the lists you import. An imported list is read for songs and playlists; the file itself is not kept.',
            'How you use it: plays, skips and likes, your queue and position, your requests, the artists you follow, and the wrong songs you report.',
            'What you share: chat messages, and links to songs you share with their visit counts. Chat messages are not end-to-end encrypted.',
            'What you connect: a Last.fm or ListenBrainz connection and the notification address of a device, each only if you set it up.'
          ]
        },
        {
          kind: 'paragraph',
          text: 'The server uses this to run the app for you, and for nothing else. Other people see only what you share with them. Stored audio files are shared between libraries to save space, and nobody is told who else has a song.'
        },
        {
          kind: 'paragraph',
          text: 'Some of it goes to other services. Song titles and artists go to the music databases listed further down, and to the places a song you asked for is fetched from, without your name. Your plays go to Last.fm or ListenBrainz if you connected one. Notifications go through the service of your browser or phone maker. Sign-in links, invitations and the confirmation that an account was deleted are emailed through Resend.'
        },
        {
          kind: 'paragraph',
          text: 'You can download your data in Settings, then Account, and ask there for your account to be deleted.'
        },
        {
          kind: 'links',
          items: [
            { label: 'What deleting an account removes', href: '/delete-account' },
            { label: 'Terms for accounts (draft)', href: '/terms' }
          ]
        }
      ]
    },
    {
      heading: 'The phone app (iOS and Android)',
      blocks: [
        {
          kind: 'paragraph',
          text: 'The MusicHoarder app is the same web app in a native frame: it loads the pages of whichever MusicHoarder server you connect it to. It ships with no server built in, and the address you enter is stored on your phone and in its own backups, nowhere else. Because it shows that server’s pages, everything described above for the website (analytics, the session cookie, email for sign-in links) applies inside the app as well, and for a self-hosted server whatever that server does. The app itself adds only this:'
        },
        {
          kind: 'list',
          items: [
            'No tracking, analytics, crash-reporting or advertising SDK of its own.',
            'Music plays through the phone’s own media player, which shows what is playing on the lock screen and in the notification. Audio streams straight from your server and goes nowhere else.',
            'Kept on the phone: the songs you choose to keep for offline listening, and what the Home Screen widgets show (the last track, recently played albums and their covers). None of it is sent anywhere, and signing out removes it.',
            'Notifications, on an iPhone only and only if you turn them on: Apple gives the app a device token, which your server stores with your account and uses to send notifications through Apple. It is deleted when you turn notifications off or sign out.',
            'Permissions: internet access, plus what Android needs to keep music playing in the background (a media-playback foreground service and a wake lock), access to the local network (for a server in your home), the network state (to download over Wi-Fi only), and the camera, which it asks for when you scan a pairing code. No location, contacts, microphone or file access.',
            'Signing in with an email link hands a one-time token to the app through a musichoarder:// link; it is used only to sign you in.'
          ]
        }
      ]
    },
    {
      heading: 'Your self-hosted instance',
      blocks: [
        {
          kind: 'paragraph',
          text: 'When you run MusicHoarder yourself, you are the data controller and the maintainer has no access to anything. Your audio files, your PostgreSQL database and your API credentials stay on your infrastructure. The maintainer receives no telemetry from installed instances — there is no phone-home, no usage beacon and no crash reporting built into the application.'
        },
        {
          kind: 'paragraph',
          text: 'Your instance does talk to third parties on your behalf, mostly for metadata:'
        },
        {
          kind: 'list',
          items: [
            'Fingerprints and track durations go to AcoustID, and release lookups go to MusicBrainz, to identify songs.',
            'Spotify, Deezer, Apple Music and the Cover Art Archive are queried for metadata, artwork and album details. Connecting your own Spotify account through OAuth is optional and only used to import your liked songs and playlists.',
            'LRCLIB is queried for synced lyrics. Apple Music lyrics come through the third-party Paxsenix proxy, which receives only the Apple Music song ID (looked up through iTunes search by title and artist). If you turn Genius on, it is asked for plain lyrics when neither has any.',
            'If you enable AI match grading or AI lyrics transcription, the corresponding request is sent to whichever OpenAI-compatible endpoint you configured, using your own key. For transcription that includes the audio of the song.',
            'Downloads, email, notifications and scrobbling each contact their own service, and only if you use them.'
          ]
        },
        {
          kind: 'paragraph',
          text: 'Every one of those is optional, and each can be turned off in configuration.'
        }
      ]
    },
    {
      heading: 'Your choices and contact',
      blocks: [
        {
          kind: 'paragraph',
          text: 'To turn analytics off in this browser, use the switch at the bottom of this page, or in the app Settings, then Preferences, then Privacy: nothing is recorded or sent from then on. You can also browse with an ad or tracker blocker and everything except the demo will work normally; the analytics script fails closed. To remove the demo session cookie, sign out or clear cookies for this domain. Browsing this site creates no account and no stored profile, and the analytics are anonymous and not tied to anyone, so there is nothing per person in them to export or delete. If you have an account on musichoarder.app, you can download its data in Settings, then Account, and ask for the account, or some of its data, to be deleted: the delete-account page below says how, what is removed and what is kept.'
        },
        {
          kind: 'links',
          items: [
            { label: 'Privacy questions and data requests', href: '/contact' },
            {
              label: 'Delete your account or data',
              href: '/delete-account',
              note: 'for accounts on musichoarder.app'
            },
            { label: 'Security disclosure policy', href: `${REPO_URL}/security` },
            {
              label: 'Read the source',
              href: REPO_URL,
              note: 'every claim on this page is verifiable in the repository'
            }
          ]
        }
      ]
    }
  ]
};

const PROJECT_EMAIL = 'musichoarder.mail@jeffreyyvdb.com';

export const deleteAccountPage: ProsePage = {
  path: '/delete-account',
  title: 'Delete your MusicHoarder account',
  description:
    'How to ask for your MusicHoarder account, or some of its data, to be deleted: what to send, what is removed, what is kept, and how long it takes.',
  updated: '2026-12-26',
  sections: [
    {
      heading: 'How to ask',
      blocks: [
        {
          kind: 'paragraph',
          text: `This page is for accounts on musichoarder.app, run by the MusicHoarder maintainer, and for the MusicHoarder app for Android and iPhone signed in to it. An administrator carries out each deletion, so it starts with a request. There are two ways to make one:`
        },
        {
          kind: 'list',
          items: [
            'In the app or on the website: sign in, open Settings, then Account, and choose "Delete account" at the bottom. You can take the request back there until the account is deleted.',
            `By email: write to ${PROJECT_EMAIL} from the address you sign in with, and say "Delete my MusicHoarder account". If you cannot write from that address, name it in the message; you will be asked to confirm from it before anything is deleted.`
          ]
        },
        {
          kind: 'links',
          items: [
            {
              label: 'Email a deletion request',
              href: `mailto:${PROJECT_EMAIL}?subject=${encodeURIComponent('Delete my MusicHoarder account')}`,
              note: PROJECT_EMAIL
            }
          ]
        },
        {
          kind: 'paragraph',
          text: `Settings shows that a request made there has been received; an emailed one gets a reply. Requests are completed within 30 days, and the server then sends an email to the address you signed in with. If you have heard nothing by then, write to ${PROJECT_EMAIL}. A deletion cannot be undone.`
        },
        {
          kind: 'paragraph',
          text: 'If you want a copy of your data, download it first: Settings, then Account, has a button for it. The copy lists your data. It does not contain the audio files.'
        }
      ]
    },
    {
      heading: 'Deleting some data, not the account',
      blocks: [
        {
          kind: 'paragraph',
          text: 'You can also ask for part of your data to be deleted and keep the account — for example your chat messages, your play history, or your likes. Ask by email, and say which data you mean. These requests are also completed within 30 days.'
        }
      ]
    },
    {
      heading: 'What is deleted',
      blocks: [
        {
          kind: 'paragraph',
          text: 'When an account is deleted, these are erased from the server:'
        },
        {
          kind: 'list',
          items: [
            'Your name, email address and password.',
            'Your sessions, sign-in links and passkeys, so every device you were signed in on is signed out.',
            'The chat messages you sent. A conversation in which nobody else wrote anything goes too.',
            'Your likes, play counts, play history, the songs you skipped and other listening state.',
            'Your playlists, your song requests, the artists you follow, and your playback-sync state (the queue and position shared between your devices).',
            'Your connections to Spotify, Last.fm and ListenBrainz, and what was imported from them.',
            'Notification subscriptions for your devices.',
            'Songs you saved for offline listening in the phone app: the app removes them the next time it is opened and reaches the server, even if you were signed out by then.',
            'Share links you created, with their visit counts.',
            'Invites tied to your email address, and any access to a library that you had or gave.'
          ]
        }
      ]
    },
    {
      heading: 'What may be kept',
      blocks: [
        {
          kind: 'list',
          items: [
            'Stored music files, because other libraries can use the same file. An administrator removes files that nobody uses, by hand.',
            'A record of which songs were in your library and which you reported as wrong, without your likes, plays or notes. The server needs it so that it does not hand your files to someone else’s library. It carries an internal number that no longer leads to a name or an email address.',
            'In a conversation where someone else wrote, their messages stay for them, and your place in it reads "Deleted account".',
            'A code for each device that was signed in, so the app on it can learn that the account is gone. It expires when that sign-in would have.',
            'Server and Cloudflare logs hold the usual technical data of requests (IP address, user agent, requested path). They are not linked to your account and roll over on their own.',
            'Usage analytics (a self-hosted Umami instance) are anonymous and aggregated. They are not tied to an account, so there is nothing in them to delete per person.'
          ]
        },
        {
          kind: 'paragraph',
          text: 'See the privacy page for everything this site processes.'
        }
      ]
    },
    {
      heading: 'Self-hosted instances and the demo',
      blocks: [
        {
          kind: 'paragraph',
          text: "MusicHoarder is open-source software that anyone can run on their own server. If your account is on someone else's instance — the app was connected to an address other than musichoarder.app — ask that instance's administrator. The maintainer has no access to other instances and cannot delete anything on them."
        },
        {
          kind: 'paragraph',
          text: 'The demo account is shared and holds no personal data, so there is nothing to delete for it. Signing out removes its session cookie.'
        },
        {
          kind: 'links',
          items: [
            { label: 'Privacy at MusicHoarder', href: '/privacy' },
            { label: 'Other ways to reach the project', href: '/contact' }
          ]
        }
      ]
    }
  ]
};

export const termsPage: ProsePage = {
  path: '/terms',
  title: 'Terms for musichoarder.app accounts (draft)',
  description:
    'A draft of the terms for an invited account on musichoarder.app: what you get, what you may not do, and how it ends.',
  updated: '2026-12-24',
  sections: [
    {
      heading: 'This is a draft',
      blocks: [
        {
          kind: 'paragraph',
          text: 'These terms are a draft that the maintainer still has to check. They can change before they apply, and they are not legal advice.'
        }
      ]
    },
    {
      heading: 'What these terms cover',
      blocks: [
        {
          kind: 'paragraph',
          text: 'They cover accounts on musichoarder.app, run by the MusicHoarder maintainer, on the website and in the MusicHoarder app. They do not cover the MusicHoarder software: anyone can run it on their own server under its MIT license, and that server’s administrator sets the rules there.'
        }
      ]
    },
    {
      heading: 'Your account',
      blocks: [
        {
          kind: 'list',
          items: [
            'An account is by invitation and costs nothing.',
            'It is for you alone. Do not share your sign-in links or let somebody else use your account.',
            'What you may do depends on what an administrator has turned on for you, and requests have limits.'
          ]
        }
      ]
    },
    {
      heading: 'The music in your library',
      blocks: [
        {
          kind: 'list',
          items: [
            'You are responsible for the music you add, request or share. Only do that with music you have the right to use.',
            'Your library is yours to change. What you remove or correct there changes nothing in anyone else’s library.',
            'The server stores one copy of a file, also when several libraries use it.',
            'A song can be missing, wrong or of poor quality. You can report it and ask for another copy.',
            'Do not use this service as the only place you keep something. There is no promise that a song stays available.'
          ]
        }
      ]
    },
    {
      heading: 'What you may not do',
      blocks: [
        {
          kind: 'list',
          items: [
            'Get around the limits, or try to reach another person’s account or data.',
            'Overload the server, or use a script to fetch the library in bulk.',
            'Sell access, or make the music public. Share links are for people you know.',
            'Use chats to harass people or to send anything illegal.'
          ]
        }
      ]
    },
    {
      heading: 'What to expect from the service',
      blocks: [
        {
          kind: 'paragraph',
          text: 'One person runs this service in their spare time. It can be slow, down or changed without notice, and features can go. It comes as it is, without a guarantee. This does not limit rights the law gives you.'
        }
      ]
    },
    {
      heading: 'How it ends',
      blocks: [
        {
          kind: 'list',
          items: [
            'You can leave at any time. Settings, then Account, has your data to download and the request to delete your account.',
            'An administrator can close an account that breaks these terms, or remove music after a complaint from a rights holder.',
            'If the whole service stops, you are told by email, with time to download your data where possible.'
          ]
        },
        {
          kind: 'links',
          items: [
            { label: 'Delete your account or data', href: '/delete-account' },
            { label: 'Privacy at MusicHoarder', href: '/privacy' },
            {
              label: 'Questions, or a complaint about music on this service',
              href: `mailto:${PROJECT_EMAIL}`,
              note: PROJECT_EMAIL
            }
          ]
        }
      ]
    }
  ]
};

/** Every prose page, in the order they should appear in a sitemap or navigation list. */
export const prosePages: ProsePage[] = [
  aboutPage,
  contactPage,
  privacyPage,
  termsPage,
  deleteAccountPage
];
