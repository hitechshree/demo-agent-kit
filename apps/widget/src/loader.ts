// widget.js entry (IIFE, <= 15 KB gzipped). The build names the IIFE `DemoAgent`, so its default export becomes
// `window.DemoAgent`, the only global the widget creates. A second copy of the script reuses the first instance.
import { boot, findScript, type DemoAgentApi } from './shared/boot.ts';

declare global {
  interface Window {
    DemoAgent?: DemoAgentApi;
  }
}

const api: DemoAgentApi = window.DemoAgent ?? boot(findScript(document));
window.DemoAgent = api;

export default api;
