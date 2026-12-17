import { Injectable } from '@angular/core';

/** Leaves the console for a provider's consent page; a seam so tests never navigate. */
@Injectable({ providedIn: 'root' })
export class ExternalNavigation {
  go(url: string): void {
    window.location.assign(url);
  }
}
