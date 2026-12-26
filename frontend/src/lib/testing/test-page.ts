import type { SessionUser } from '#lib/auth/session-types.ts';

export const ADMIN: SessionUser = {
  id: 'u1',
  email: 'owner@example.com',
  displayName: null,
  role: 'Admin',
  isAdmin: true,
  capabilities: ['DownloadMusic']
};

export const REQUESTER: SessionUser = {
  id: 'u1',
  email: 'user@example.com',
  displayName: null,
  role: 'Member',
  isAdmin: false,
  capabilities: ['DownloadMusic']
};

export const MEMBER: SessionUser = {
  id: 'u1',
  email: 'user@example.com',
  displayName: null,
  role: 'Member',
  isAdmin: false,
  capabilities: []
};

export const DEMO: SessionUser = {
  id: 'u1',
  email: 'user@example.com',
  displayName: null,
  role: 'Demo',
  isAdmin: false,
  capabilities: []
};

export function testPage(path: string, user: SessionUser = ADMIN) {
  return {
    url: new URL(path, 'http://localhost'),
    data: { user }
  };
}
