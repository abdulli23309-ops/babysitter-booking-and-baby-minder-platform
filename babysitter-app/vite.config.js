import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import crypto from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'

const pocSsl = 'E:/MiroTalkPOC/app/ssl'

// Deterministic SHA-256 hash of the inline module preamble injected by
// @vitejs/plugin-react during development HMR (no 'unsafe-inline' or 'unsafe-eval').
const reactRefreshPreamble = [
  'import { injectIntoGlobalHook } from "/@react-refresh";',
  'injectIntoGlobalHook(window);',
  'window.$RefreshReg$ = () => {};',
  'window.$RefreshSig$ = () => (type) => type;',
].join('\n')

const reactRefreshHash = `'sha256-${crypto.createHash('sha256').update(reactRefreshPreamble, 'utf8').digest('base64')}'`

const devCsp = [
  "default-src 'self'",
  `script-src 'self' https://localhost:5173 ${reactRefreshHash}`,
  "style-src 'self' 'unsafe-inline'",
  "img-src 'self' data: blob: https://*.tile.openstreetmap.org",
  "media-src 'self' blob:",
  "connect-src 'self' https://localhost:44368 https://localhost:5173 wss://localhost:5173 https://*:3010 wss://*:3010 https://*:5173 wss://*:5173 https://nominatim.openstreetmap.org",
  "frame-src 'self' https://localhost:5173 https://*:3010 https://*:5173",
  "base-uri 'self'",
].join('; ') + ';'

const previewCsp = [
  "default-src 'self'",
  "script-src 'self'",
  "style-src 'self' 'unsafe-inline'",
  "img-src 'self' data: blob: https://*.tile.openstreetmap.org",
  "media-src 'self' blob:",
  "connect-src 'self' https://nominatim.openstreetmap.org",
  "frame-src 'self'",
  "base-uri 'self'",
].join('; ') + ';'

export default defineConfig(({ command }) => {
  const httpsOptions = command === 'serve'
    ? {
        key: fs.readFileSync(process.env.VITE_TLS_KEY || path.join(pocSsl, 'key.pem')),
        cert: fs.readFileSync(process.env.VITE_TLS_CERT || path.join(pocSsl, 'cert.pem')),
      }
    : undefined

  return {
    plugins: [react()],
    server: {
      host: '0.0.0.0',
      port: 5173,
      // Avoid Vite silently moving to 5174+ when the expected LAN port is busy;
      // the launcher, firewall rule, and phone URL all use port 5173.
      strictPort: true,
      https: httpsOptions,
      headers: {
        'Content-Security-Policy': devCsp,
      },
      proxy: {
        '/api': {
          target: 'https://localhost:44368',
          changeOrigin: true,
          // DEV ONLY: the backend runs under IIS Express with its own self-signed
          // certificate, which Node cannot verify (DEPTH_ZERO_SELF_SIGNED_CERT).
          // Verifying it makes every /api call fail as a 502 from the proxy before
          // it reaches the API, so verification is off for this localhost hop only.
          // The browser must still trust the certificate for the app->backend leg,
          // and none of this weakens the MiroTalk/media path. Do not copy to a deploy.
          secure: false,
        },
      },
    },
    preview: {
      headers: {
        'Content-Security-Policy': previewCsp,
      },
    },
  }
})
