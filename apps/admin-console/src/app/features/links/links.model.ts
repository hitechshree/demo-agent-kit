import { LinkSummary } from '../../core/api/api.models';

export type LinkState = 'active' | 'expired' | 'used up';

export function linkState(link: LinkSummary, now: Date): LinkState {
  if (Date.parse(link.expires_at) <= now.getTime()) return 'expired';
  return link.uses >= link.max_uses ? 'used up' : 'active';
}

/** Who the link is for: name, then company, then email. */
export function linkLabel(link: LinkSummary): string {
  const p = link.prefill;
  const who = [p.name, p.company ? `(${p.company})` : null].filter((x) => x).join(' ');
  return who !== '' ? who : (p.email ?? 'Anyone with the link');
}

/** Template for the bulk upload (header row the API reads). */
export const BULK_TEMPLATE = 'name,email,company,role,reason_contacted\r\nPriya Sharma,priya@acme.com,Acme,VP Sales,Asked for a demo\r\n';
