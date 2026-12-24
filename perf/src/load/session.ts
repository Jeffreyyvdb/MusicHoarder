// The two accounts the load test and the contract lock ask as.

import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { StackConfig } from '../config.ts';
import { signIn, target } from '../stack.ts';
import { MEMBER_EMAIL } from './fixtures.ts';
import type { Caller } from './routes.ts';

export type Sessions = Record<Caller, Record<string, string>>;

export async function sessions(cfg: StackConfig): Promise<Sessions> {
  const file = join(cfg.workDir, 'member-session.json');
  const works = async (cookie: string) =>
    (await fetch(`${cfg.apiUrl}/api/auth/me`, { headers: { cookie } })).ok;
  let cookie = existsSync(file) ? (JSON.parse(readFileSync(file, 'utf8')) as string) : '';
  if (!cookie || !(await works(cookie))) {
    cookie = (await signIn(cfg, join(cfg.workDir, 'logs/api.log'), MEMBER_EMAIL)).cookies.join(
      '; '
    );
    writeFileSync(file, JSON.stringify(cookie), { mode: 0o600 });
  }
  return { owner: target(cfg).headers, member: { cookie }, anonymous: {} };
}
