import { HttpErrorResponse, HttpInterceptorFn, HttpStatusCode } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, switchMap, throwError } from 'rxjs';
import { environment } from '../../../environments/environment';
import { AuthService } from './auth.service';

function isUnauthorized(error: unknown): boolean {
  return error instanceof HttpErrorResponse && error.status === HttpStatusCode.Unauthorized;
}

/**
 * On a 401 from the API, tries one silent token refresh and retries the request once; if the refresh fails or the
 * retry is still 401, signs out locally and goes to /login. Must run before the OIDC `authInterceptor` so the retry
 * gets the new token. Calls outside the API (the IdP itself) are left alone, so a refresh can never loop.
 */
export const sessionExpiryInterceptor: HttpInterceptorFn = (req, next) => {
  if (!req.url.startsWith(`${environment.apiBase}/`)) return next(req);
  const auth = inject(AuthService);
  return next(req).pipe(
    catchError((error: unknown) => {
      if (!isUnauthorized(error)) return throwError(() => error);
      return auth.refreshSession().pipe(
        switchMap((refreshed) => {
          if (!refreshed) {
            auth.sessionExpired();
            return throwError(() => error);
          }
          return next(req).pipe(
            catchError((retryError: unknown) => {
              if (isUnauthorized(retryError)) auth.sessionExpired();
              return throwError(() => retryError);
            }),
          );
        }),
      );
    }),
  );
};
