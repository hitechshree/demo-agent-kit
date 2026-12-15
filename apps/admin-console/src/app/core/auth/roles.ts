/** Admin roles of 03-api.md section 1, lowest to highest; each admits every lower one. */
export const ROLES = ['viewer', 'editor', 'admin', 'owner'] as const;
export type Role = (typeof ROLES)[number];

export interface AdminUser {
  sub: string;
  email: string | null;
  role: Role;
  tenantId: string;
}

export function isRole(value: unknown): value is Role {
  return typeof value === 'string' && (ROLES as readonly string[]).includes(value);
}

/** True when `role` is `minimum` or higher. */
export function roleAtLeast(role: Role | null | undefined, minimum: Role): boolean {
  if (!role) return false;
  return ROLES.indexOf(role) >= ROLES.indexOf(minimum);
}

/**
 * Reads the console user from OIDC id-token claims (`sub`, `email`, `role`, `tenant_id`). Returns null when a claim the
 * console relies on is missing, so a token without a role is treated as signed out (the API rejects it anyway).
 */
export function toAdminUser(claims: unknown): AdminUser | null {
  if (typeof claims !== 'object' || claims === null) return null;
  const c = claims as Record<string, unknown>;
  const sub = c['sub'];
  const tenantId = c['tenant_id'];
  const role = c['role'];
  if (typeof sub !== 'string' || typeof tenantId !== 'string' || !isRole(role)) return null;
  const email = c['email'];
  return { sub, tenantId, role, email: typeof email === 'string' ? email : null };
}
