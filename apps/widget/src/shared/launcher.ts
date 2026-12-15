// Launcher pill (state `idle`): label + small waveform icon, bottom corner, 16 px margin. Part of the loader, so
// it stays tiny; the modal and its styles come with widget-app.js.
import type { WidgetConfig } from './config.ts';

export const LAUNCHER_CSS = `
:host { all: initial; }
.launcher { position:fixed; bottom:16px; z-index:2147483645; display:inline-flex; align-items:center; gap:8px;
  padding:10px 18px; border-radius:999px; border:0; background:#1546c0; color:#fff; cursor:pointer;
  font:600 15px/1.2 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif; box-shadow:0 6px 20px rgba(0,0,0,.25); }
.launcher.right { right:16px; } .launcher.left { left:16px; }
.launcher:focus-visible { outline:3px solid #8fb0ff; outline-offset:3px; }
.launcher[hidden] { display:none; }
.launcher svg { width:18px; height:18px; }
@media (prefers-reduced-motion: no-preference) { .launcher { transition:transform .15s; }
  .launcher:hover { transform:translateY(-2px); } }
`;

const SVG_NS = 'http://www.w3.org/2000/svg';

function waveIcon(): SVGSVGElement {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('viewBox', '0 0 18 18');
  svg.setAttribute('aria-hidden', 'true');
  [3, 7, 11, 15].forEach((x, i) => {
    const height = [6, 12, 9, 5][i] ?? 6;
    const bar = document.createElementNS(SVG_NS, 'rect');
    bar.setAttribute('x', String(x - 1));
    bar.setAttribute('y', String(9 - height / 2));
    bar.setAttribute('width', '2');
    bar.setAttribute('height', String(height));
    bar.setAttribute('rx', '1');
    bar.setAttribute('fill', 'currentColor');
    svg.append(bar);
  });
  return svg;
}

export function createLauncher(config: WidgetConfig): HTMLButtonElement {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = `launcher ${config.position === 'bottom-left' ? 'left' : 'right'}`;
  button.setAttribute('aria-haspopup', 'dialog');
  button.setAttribute('aria-label', `${config.label}: open a live product demo`);
  const label = document.createElement('span');
  label.textContent = config.label;
  button.append(waveIcon(), label);
  return button;
}
