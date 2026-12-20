import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { App } from '../app';
import { routes } from '../app.routes';
import { AuthService } from '../core/auth/auth.service';
import { fakeAuth } from '../../testing/fakes';
import { NAV, Shell } from './shell';

describe('Shell', () => {
  it('shows the v0 navigation and the signed-in user, and signs out', async () => {
    const auth = fakeAuth('editor');
    const logout = vi.spyOn(auth, 'logout');
    TestBed.configureTestingModule({
      imports: [Shell],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting(), { provide: AuthService, useValue: auth }],
    });
    const fixture = TestBed.createComponent(Shell);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect([...el.querySelectorAll('mat-nav-list a')].map((a) => a.textContent.trim())).toEqual(
      NAV.filter((n) => n.minRole !== 'admin').map((n) => n.label),
    );
    expect(NAV.map((n) => n.label)).toContain('Audit log');
    expect(el.querySelector('[data-testid="user"]')?.textContent).toBe('admin@local.test (editor)');
    [...el.querySelectorAll('button')].find((b) => b.textContent.includes('Sign out'))?.click();
    expect(logout).toHaveBeenCalled();
  });

  it('the app routes send signed-out users to the login page', async () => {
    TestBed.configureTestingModule({ imports: [App], providers: [provideRouter(routes), { provide: AuthService, useValue: fakeAuth(null) }] });
    const fixture = TestBed.createComponent(App);
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/sessions');
    await fixture.whenStable();
    expect(router.url).toBe('/login');
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="sign-in"]')).not.toBeNull();
  });
});
