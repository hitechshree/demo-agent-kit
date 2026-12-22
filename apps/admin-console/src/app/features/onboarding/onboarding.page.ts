import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatSelectModule } from '@angular/material/select';
import { Router, RouterLink } from '@angular/router';
import { OnboardingStepKey } from '../../core/api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { formatDuration } from '../../shared/duration';
import { ProblemBanner } from '../../shared/problem-banner';
import { SettingsApi } from '../settings/settings.api';
import { STEP_TITLES, TIME_TO_LIVE_TARGET_S, widgetSnippet } from './onboarding.model';
import { OnboardingStore } from './onboarding.store';

/**
 * Onboarding wizard (06-frontend.md 3.2: Apps + Personas + Knowledge): progress checklist derived by the API
 * (GET /v1/apps/{id}/onboarding), a time-to-live tracker against the one-working-day target, and an action per step.
 */
@Component({
  selector: 'da-onboarding-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [OnboardingStore],
  imports: [
    DatePipe,
    FormsModule,
    MatButtonModule,
    MatChipsModule,
    MatFormFieldModule,
    MatInputModule,
    MatProgressBarModule,
    MatSelectModule,
    ProblemBanner,
    RouterLink,
  ],
  templateUrl: './onboarding.page.html',
  styleUrl: './onboarding.page.scss',
})
export class OnboardingPage implements OnInit {
  /** Route parameter `/onboarding/:appId` (optional). */
  readonly appId = input<string | undefined>(undefined);

  protected readonly store = inject(OnboardingStore);
  protected readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  private readonly settings = inject(SettingsApi);
  /** Publishable widget key (admins can read tenant settings); others see a placeholder. */
  protected readonly widgetKey = signal<string | null>(null);

  protected readonly titles = STEP_TITLES;
  protected readonly targetLabel = formatDuration(TIME_TO_LIVE_TARGET_S);
  protected readonly creating = signal(false);
  protected readonly open = signal<OnboardingStepKey | null>(null);

  // New app form
  protected readonly name = signal('');
  protected readonly baseUrl = signal('');
  protected readonly loginMethod = signal('password');
  protected readonly appValid = computed(() => this.name().trim() !== '' && /^https?:\/\/\S+$/.test(this.baseUrl().trim()));

  // Credentials form (cleared after saving; never shown again)
  protected readonly username = signal('');
  protected readonly password = signal('');
  protected readonly totp = signal('');

  protected readonly mapText = signal('');

  protected readonly expanded = computed(() => this.open() ?? this.store.next());
  protected readonly trackerText = computed(() => {
    const t = this.store.tracker();
    if (!t) return '';
    return t.live ? `Live after ${formatDuration(t.seconds)}` : `${formatDuration(t.seconds)} since the app was created; not live yet`;
  });
  protected readonly snippet = computed(() => widgetSnippet(this.store.appId() ?? '<app id>', this.widgetKey()));

  ngOnInit(): void {
    this.store.load(this.appId() ?? null);
    if (this.auth.can('admin')) {
      // The snippet falls back to a placeholder when settings cannot be read.
      this.settings.get().subscribe({ next: (s) => this.widgetKey.set(s.widget_key), error: () => this.widgetKey.set(null) });
    }
  }

  protected choose(appId: string): void {
    this.open.set(null);
    this.store.select(appId);
    void this.router.navigate(['/onboarding', appId]);
  }

  protected toggle(key: OnboardingStepKey): void {
    this.open.set(this.expanded() === key ? null : key);
  }

  protected createApp(): void {
    if (!this.appValid()) return;
    const base = this.baseUrl().trim().replace(/\/+$/, '');
    this.store.createApp(
      {
        name: this.name().trim(),
        base_url: base,
        url_allowlist: [`${base}/**`],
        login_method: this.loginMethod(),
        reset_method: null,
        reset_hook_url: null,
        zoom_percent: null,
        viewport_width: null,
        viewport_height: null,
      },
      (app) => {
        this.creating.set(false);
        this.name.set('');
        this.baseUrl.set('');
        this.open.set(null);
        void this.router.navigate(['/onboarding', app.id]);
      },
    );
  }

  protected saveCredentials(): void {
    if (this.username().trim() === '' || this.password() === '') return;
    const totp = this.totp().trim();
    this.store.saveCredentials(
      { username: this.username().trim(), password: this.password(), totp_secret: totp === '' ? null : totp },
      () => {
        this.username.set('');
        this.password.set('');
        this.totp.set('');
        this.open.set(null);
      },
    );
  }

  protected async readMapFile(event: Event): Promise<void> {
    const file = event.target instanceof HTMLInputElement ? event.target.files?.item(0) : null;
    if (file) this.mapText.set(await file.text());
  }

  protected importMap(): void {
    if (this.mapText().trim() !== '') this.store.importMap(this.mapText());
  }
}
