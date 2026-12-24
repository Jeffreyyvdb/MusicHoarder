// What the load test and the contract lock need beyond the seeded library: songs without any
// artwork (their covers answer 404, which is most of production's slow covers) and a second
// account, a member who sees part of the owner's library through grants. Written straight to the
// throwaway database, once; running it again changes nothing.

import { spawnSync } from 'node:child_process';
import { existsSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import type { StackConfig } from '../config.ts';
import { psql } from '../stack.ts';

export const MEMBER_EMAIL = 'member@perf.invalid';
const MEMBER_ID = '00000000-0000-4000-8000-0000000000aa';
const OWNER = `(select "OwnerUserId" from "Songs" group by 1 order by count(*) desc limit 1)`;

/** One song in six has no artwork. The demo account's rows have no files to begin with. */
const artlessRows = `"Id" % 6 = 0 and not "IsSynthetic"`;

export function ensureFixtures(cfg: StackConfig) {
  const artless = join(cfg.workDir, 'templates', 'artless.flac.bin');
  if (!existsSync(artless)) {
    const input = join(cfg.workDir, 'templates', 'template-0.flac');
    const audioOnly = ['-map', '0:a', '-c:a', 'copy', '-f', 'flac', artless];
    const made = spawnSync('ffmpeg', ['-v', 'error', '-y', '-i', input, ...audioOnly]);
    if (made.status !== 0)
      throw new Error(`ffmpeg could not make the artless track: ${made.stderr}`);
    spawnSync('touch', ['-d', '2025-01-01T12:00:00Z', artless]);
  }

  const marked = psql(cfg, `select count(*) from "Users" where "Id" = '${MEMBER_ID}'`)[0]![0];
  if (marked !== '0') return;

  // The rows keep their file names; the files behind them become links to a track with no picture.
  const rows = psql(
    cfg,
    `select "Id", "SourcePath", coalesce("DestinationPath", '') from "Songs" where ${artlessRows}`
  );
  for (const [, source, destination] of rows) {
    for (const path of [source!, destination ?? ''].filter(Boolean)) {
      rmSync(path, { force: true });
      const linked = spawnSync('ln', [artless, path]);
      if (linked.status !== 0) throw new Error(`could not link ${path}: ${linked.stderr}`);
    }
  }
  const size = Bun.file(artless).size;
  psql(
    cfg,
    `begin;
     update "Songs" set "HasCoverArt" = false, "FileSizeBytes" = ${size} where ${artlessRows};
     insert into "Users" ("Id", "Email", "EmailNormalized", "DisplayName", "Role", "Capabilities", "IsDisabled", "CreatedAtUtc")
       values ('${MEMBER_ID}', '${MEMBER_EMAIL}', upper('${MEMBER_EMAIL}'), 'Perf member', 2, 2, false, '2026-01-01');
     insert into "LibraryShareGrants" ("OwnerUserId", "GranteeUserId", "Scope", "ArtistKey", "ArtistDisplay", "CreatedAtUtc")
       select ${OWNER}, '${MEMBER_ID}', 1, lower("AlbumArtist"), "AlbumArtist", '2026-01-01'
         from "Songs" group by "AlbumArtist" order by count(*) desc, "AlbumArtist" limit 12;
     commit;`
  );
  psql(cfg, 'vacuum analyze');
}
