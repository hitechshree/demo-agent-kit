import { DatePipe, JsonPipe } from '@angular/common';
import {
  ChangeDetectionStrategy,
  Component,
  ElementRef,
  OnInit,
  computed,
  inject,
  input,
  signal,
  viewChild,
} from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatChipsModule } from '@angular/material/chips';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatTabsModule } from '@angular/material/tabs';
import { RouterLink } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { ProblemBanner } from '../../shared/problem-banner';
import { BriefPanel } from './brief-panel';
import { TranscriptLine, activeLineIndex, formatClock } from './replay';
import { SessionDetailStore } from './session-detail.store';

/**
 * Session detail (06-frontend.md 3.2): recording synced to the transcript (click a line to seek), and tabs for the
 * brief, tool events, per-turn reasoning and qualification. Missing recording or brief shows an empty state.
 */
@Component({
  selector: 'da-session-detail-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [SessionDetailStore],
  imports: [
    DatePipe,
    JsonPipe,
    RouterLink,
    MatButtonModule,
    MatChipsModule,
    MatProgressBarModule,
    MatTabsModule,
    ProblemBanner,
    BriefPanel,
  ],
  templateUrl: './session-detail.page.html',
  styleUrl: './session-detail.page.scss',
})
export class SessionDetailPage implements OnInit {
  /** Route parameter (withComponentInputBinding). */
  readonly id = input.required<string>();

  protected readonly store = inject(SessionDetailStore);
  protected readonly auth = inject(AuthService);
  protected readonly clock = formatClock;
  protected readonly currentS = signal(0);
  protected readonly activeIndex = computed(() => activeLineIndex(this.store.transcript(), this.currentS()));
  protected readonly recording = computed(() => this.store.detail()?.links.recording ?? null);
  private readonly video = viewChild<ElementRef<HTMLVideoElement>>('video');

  ngOnInit(): void {
    this.store.load(this.id());
  }

  protected seek(line: TranscriptLine): void {
    this.currentS.set(line.offsetS);
    const video = this.video()?.nativeElement;
    if (video) video.currentTime = line.offsetS;
  }

  protected onTimeUpdate(event: Event): void {
    const target = event.target;
    if (target instanceof HTMLMediaElement) this.currentS.set(target.currentTime);
  }
}
