// Modal styles, scoped by the closed shadow root. System fonts only; contrast >= 4.5:1 in both themes.
export const APP_CSS = `
:host { --da-bg:#ffffff; --da-fg:#14171a; --da-muted:#4a5560; --da-line:#d3d9df; --da-accent:#1546c0;
  --da-accent-fg:#ffffff; --da-panel:#f4f6f8; --da-danger:#b3261e; }
:host([data-theme="dark"]) { --da-bg:#16191d; --da-fg:#f1f3f5; --da-muted:#b8c1ca; --da-line:#3a4249;
  --da-accent:#8fb0ff; --da-accent-fg:#0b1220; --da-panel:#20252a; --da-danger:#ff8a80; }
@media (prefers-color-scheme: dark) { :host([data-theme="auto"]) { --da-bg:#16191d; --da-fg:#f1f3f5;
  --da-muted:#b8c1ca; --da-line:#3a4249; --da-accent:#8fb0ff; --da-accent-fg:#0b1220; --da-panel:#20252a;
  --da-danger:#ff8a80; } }
/* The hidden attribute must win over the display rules below (.rec, .lead, ...). */
[hidden] { display:none !important; }
.backdrop { position:fixed; inset:0; background:rgba(0,0,0,.55); display:flex; align-items:center;
  justify-content:center; z-index:2147483646; font:16px/1.45 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif; }
.modal { background:var(--da-bg); color:var(--da-fg); width:min(960px,96vw); height:min(640px,94vh);
  border-radius:14px; box-shadow:0 20px 60px rgba(0,0,0,.35); display:flex; flex-direction:column; overflow:hidden;
  position:relative; }
.fullscreen .modal, .modal.fullscreen { width:100vw; height:100vh; border-radius:0; }
.top { display:flex; align-items:center; gap:12px; padding:10px 14px; border-bottom:1px solid var(--da-line); }
.top .title { font-weight:600; flex:1; }
.timer { font-variant-numeric:tabular-nums; color:var(--da-muted); }
.rec { width:10px; height:10px; border-radius:50%; background:var(--da-danger); display:inline-block; }
button, select, input { font:inherit; color:inherit; }
button { border-radius:8px; border:1px solid var(--da-line); background:var(--da-panel); padding:8px 14px; cursor:pointer;
  min-height:40px; }
button.primary { background:var(--da-accent); color:var(--da-accent-fg); border-color:var(--da-accent); }
button.danger { color:var(--da-danger); }
button:focus-visible, select:focus-visible, input:focus-visible, a:focus-visible { outline:3px solid var(--da-accent);
  outline-offset:2px; }
.icon { min-width:40px; padding:6px 10px; }
.body { flex:1; display:flex; min-height:0; }
.captcha { min-height:70px; display:flex; justify-content:center; align-items:center; }
.center { flex:1; display:flex; flex-direction:column; align-items:center; justify-content:center; gap:16px;
  padding:24px; text-align:center; }
.avatar { width:72px; height:72px; border-radius:50%; background:var(--da-accent); color:var(--da-accent-fg);
  display:flex; align-items:center; justify-content:center; font-size:28px; font-weight:600; overflow:hidden;
  box-shadow:0 0 0 3px transparent; transition:box-shadow .2s; }
.avatar img { width:100%; height:100%; object-fit:cover; }
.avatar.speaking { box-shadow:0 0 0 4px var(--da-accent); }
.row { display:flex; gap:10px; flex-wrap:wrap; justify-content:center; align-items:center; }
.note { color:var(--da-muted); font-size:14px; }
.note a { color:var(--da-accent); }
button.link { background:none; border:0; color:var(--da-accent); text-decoration:underline; cursor:pointer; }
.meet form { display:flex; gap:8px; } .meet input { flex:1; min-width:0; padding:8px; border-radius:8px; border:1px solid var(--da-line); }
.spinner { width:36px; height:36px; border:4px solid var(--da-line); border-top-color:var(--da-accent);
  border-radius:50%; animation:spin 1s linear infinite; }
@keyframes spin { to { transform:rotate(360deg); } }
.stage { width:72%; background:#000; display:flex; align-items:center; justify-content:center; }
.stage video { width:100%; aspect-ratio:16/10; max-height:100%; object-fit:contain; background:#000; }
.side { width:28%; display:flex; flex-direction:column; gap:10px; padding:12px; border-left:1px solid var(--da-line);
  min-width:0; }
.who { display:flex; align-items:center; gap:10px; }
.who .avatar { width:48px; height:48px; font-size:20px; }
.captions { flex:1; overflow:hidden; display:flex; flex-direction:column; justify-content:flex-end; gap:6px;
  font-size:16px; }
.captions .you { color:var(--da-muted); }
.captions .partial { opacity:.8; }
.banner { background:var(--da-panel); border:1px solid var(--da-line); border-radius:8px; padding:8px 10px;
  font-size:14px; }
form.chat { display:flex; gap:6px; }
form.chat input, .lead input { flex:1; min-width:0; padding:8px; border-radius:8px; border:1px solid var(--da-line);
  background:var(--da-bg); }
.lead { display:flex; flex-direction:column; gap:6px; }
.controls { display:flex; gap:6px; flex-wrap:wrap; }
.controls select { border-radius:8px; border:1px solid var(--da-line); background:var(--da-bg); padding:6px; }
button[aria-pressed="true"] { background:var(--da-accent); color:var(--da-accent-fg); }
.confirm { position:absolute; inset:0; background:rgba(0,0,0,.5); display:flex; align-items:center;
  justify-content:center; }
.confirm > div { background:var(--da-bg); padding:20px; border-radius:12px; display:flex; flex-direction:column;
  gap:12px; max-width:320px; }
.sr { position:absolute; width:1px; height:1px; overflow:hidden; clip:rect(0 0 0 0); white-space:nowrap; }
.landscape { display:none; }
@media (max-width: 767px) {
  .modal { width:100vw; height:100vh; border-radius:0; }
  .body.live { flex-direction:column; }
  .stage, .side { width:100%; }
  .stage { flex:0 0 auto; }
  .side { border-left:0; border-top:1px solid var(--da-line); flex:1; }
}
@media (max-width: 767px) and (orientation: portrait) { .landscape { display:block; } }
@media (prefers-reduced-motion: reduce) { * { animation:none !important; transition:none !important; } }
`;
