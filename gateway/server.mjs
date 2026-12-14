import {readFileSync} from 'node:fs';
import {createServer} from 'node:https';
import {createGateway} from './gateway.mjs';

function secret(name) {
  return readFileSync(process.env[name], 'utf8').trim();
}

function start() {
  const gateway = createGateway({
    token:secret('VESPER_TOKEN_FILE'),
    jackettKey:secret('JACKETT_KEY_FILE'),
    jackettURL:process.env.JACKETT_URL,
    torrURL:process.env.TORRSERVER_URL
  });
  const server = createServer({
    cert:secret('TLS_CERT_FILE'), key:secret('TLS_KEY_FILE'), minVersion:'TLSv1.2',
    requestTimeout:15000, headersTimeout:10000
  }, gateway.handle);
  server.on('error', () => {
    console.error('Ошибка HTTPS. Проверьте порт и доступ к сети.');
    process.exitCode = 1;
  });
  server.listen(Number(process.env.PORT ?? 8443), () => console.info('HTTPS-шлюз Vesper запущен.'));
  const quit = async () => {
    server.close();
    server.closeAllConnections();
    try {
      await gateway.close();
    } catch {
      console.error('Не удалось подтвердить остановку потока.');
      process.exitCode = 1;
    }
  };
  process.once('SIGINT', quit);
  process.once('SIGTERM', quit);
}

try {
  start();
} catch {
  console.error('Не удалось запустить Vesper. Проверьте адреса служб, секреты и сертификат TLS.');
  process.exitCode = 1;
}
