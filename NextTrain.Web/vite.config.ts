/// <reference types="vitest/config" />
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { readFileSync } from 'node:fs'
import { defineConfig, loadEnv, type Plugin } from 'vite'

// A hosted API (VITE_API_URL, set for the website and the iPhone app): connect to it while the app's script downloads,
// so the first request needn't wait for DNS and TLS. Opening a connection doesn't wake a sleeping API; a request does.
const preconnectApi = (apiUrl: string | undefined): Plugin => ({
  name: 'preconnect-api',
  transformIndexHtml: () =>
    apiUrl?.startsWith('http')
      ? [{ tag: 'link', attrs: { rel: 'preconnect', href: new URL(apiUrl).origin, crossorigin: '' }, injectTo: 'head' }]
      : [],
})

// The app calls /api/*; in dev Vite forwards it to the local API (nginx does the same in Docker).
export default defineConfig(({ mode }) => ({
  plugins: [react(), tailwindcss(), preconnectApi(loadEnv(mode, process.cwd(), 'VITE_').VITE_API_URL)],
  // Shown in Settings.
  define: { __APP_VERSION__: JSON.stringify(JSON.parse(readFileSync(new URL('package.json', import.meta.url), 'utf8')).version) },
  server: {
    proxy: {
      '/api': {
        target: 'http://localhost:5112',
        rewrite: (path) => path.replace(/^\/api/, ''),
      },
    },
  },
  test: {
    environment: 'node',
  },
}))
