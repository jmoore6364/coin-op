// Starts the Angular dev server. Aspire passes the port in PORT; standalone it defaults to 4200.
import { spawn } from 'node:child_process';

const port = process.env.PORT ?? '4200';
const child = spawn('npx', ['ng', 'serve', '--port', port, '--proxy-config', 'proxy.conf.mjs'], {
  stdio: 'inherit',
  shell: true,
});
child.on('exit', (code) => process.exit(code ?? 0));
