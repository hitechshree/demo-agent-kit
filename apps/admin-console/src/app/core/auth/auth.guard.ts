import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { AuthService } from './auth.service';
import { Role } from './roles';

/** Signed-in users only; others go to /login. */
export const authGuard: CanActivateFn = () => {
  const auth = inject(AuthService);
  return auth.user() !== null ? true : inject(Router).createUrlTree(['/login']);
};

/** Routes that need at least `minimum` (the API enforces the same with 403). */
export function roleGuard(minimum: Role): CanActivateFn {
  return () => {
    const auth = inject(AuthService);
    if (auth.user() === null) return inject(Router).createUrlTree(['/login']);
    return auth.can(minimum) ? true : inject(Router).createUrlTree(['/sessions']);
  };
}
