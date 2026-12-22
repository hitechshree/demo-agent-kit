import { isRole, roleAtLeast, toAdminUser } from './roles';

describe('roles', () => {
  it('orders roles viewer < editor < admin < owner', () => {
    expect(roleAtLeast('owner', 'admin')).toBe(true);
    expect(roleAtLeast('admin', 'admin')).toBe(true);
    expect(roleAtLeast('editor', 'admin')).toBe(false);
    expect(roleAtLeast(null, 'viewer')).toBe(false);
    expect(roleAtLeast(undefined, 'viewer')).toBe(false);
  });

  it('recognises only known roles', () => {
    expect(isRole('viewer')).toBe(true);
    expect(isRole('root')).toBe(false);
    expect(isRole(3)).toBe(false);
  });

  it('builds the user from id-token claims', () => {
    expect(toAdminUser({ sub: 's', tenant_id: 't', role: 'admin', email: 'a@b.c' })).toEqual({
      sub: 's',
      tenantId: 't',
      role: 'admin',
      email: 'a@b.c',
    });
    expect(toAdminUser({ sub: 's', tenant_id: 't', role: 'viewer' })?.email).toBeNull();
  });

  it('rejects claims without sub, tenant or a valid role', () => {
    expect(toAdminUser(null)).toBeNull();
    expect(toAdminUser('x')).toBeNull();
    expect(toAdminUser({ sub: 's', role: 'admin' })).toBeNull();
    expect(toAdminUser({ sub: 's', tenant_id: 't', role: 'superuser' })).toBeNull();
  });
});
