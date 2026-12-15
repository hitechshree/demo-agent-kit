import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { fakeAuth } from '../../../testing/fakes';
import { LoginPage } from './login.page';

describe('LoginPage', () => {
  it('starts the sign-in flow', async () => {
    const auth = fakeAuth(null);
    const login = vi.spyOn(auth, 'login');
    TestBed.configureTestingModule({ imports: [LoginPage], providers: [provideRouter([]), { provide: AuthService, useValue: auth }] });
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();
    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('[data-testid="sign-in"]')?.click();
    expect(login).toHaveBeenCalled();
  });

  it('redirects signed-in users to sessions', async () => {
    TestBed.configureTestingModule({
      imports: [LoginPage],
      providers: [provideRouter([]), { provide: AuthService, useValue: fakeAuth('viewer') }],
    });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(LoginPage);
    await fixture.whenStable();
    expect(navigate).toHaveBeenCalledWith(['/sessions']);
  });
});
