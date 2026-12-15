import { configFromEnv, createApp } from './server.ts';

const port = Number(process.env['PORT'] ?? '4000');
createApp(configFromEnv(process.env)).listen(port, () => {
  process.stdout.write(`fixture-app listening on http://localhost:${port}\n`);
});
