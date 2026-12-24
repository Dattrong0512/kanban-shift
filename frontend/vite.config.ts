/// <reference types="vitest/config" />
import { fileURLToPath } from 'node:url'
import { defineConfig, type Plugin, type ProxyOptions } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

// Dev: run the backend (`dotnet run --project backend/KanbanShift -- --no-browser`, default port 7420),
// launch kanban-shift once more to get a sign-in tab, then use http://127.0.0.1:5173.
// The session cookie is host-scoped (not port-scoped), so the Vite origin reuses it.
// The proxy rewrites Host/Origin so the backend's strict D12 checks still pass.
const backend = process.env.KANBANSHIFT_BACKEND ?? 'http://127.0.0.1:7420'

const proxy: ProxyOptions = {
  target: backend,
  changeOrigin: true,
  configure: (p) => {
    p.on('proxyReq', (req) => req.setHeader('origin', backend))
    p.on('proxyReqWs', (req) => req.setHeader('origin', backend))
  },
}

/** The diff worker gets its languages from the page, so it needs no copy of them. */
const noLanguagesInWorker: Plugin = {
  name: 'no-languages-in-worker',
  enforce: 'pre',
  load: (id) => (id.replace(/\\/g, '/').endsWith('/features/git/diffLanguages.ts') ? 'export const bundledLanguages = {}' : null),
}

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    // The diff library would bring every language and theme of its highlighters.
    alias: {
      'shiki/langs': fileURLToPath(new URL('./src/features/git/diffLanguages.ts', import.meta.url)),
      '@pierre/highlights/themes/loader': fileURLToPath(new URL('./src/features/git/noThemes.ts', import.meta.url)),
      '@pierre/theming/themes': fileURLToPath(new URL('./src/features/git/noThemes.ts', import.meta.url)),
    },
  },
  worker: { format: 'es', plugins: () => [noLanguagesInWorker] },
  build: {
    outDir: '../backend/KanbanShift/wwwroot',
    emptyOutDir: true,
    assetsDir: 'assets',
    sourcemap: false,
    // CSP font-src/img-src are 'self' only (D12): never inline assets as data: URLs.
    assetsInlineLimit: 0,
  },
  server: {
    host: '127.0.0.1',
    port: 5173,
    strictPort: true,
    proxy: {
      '/api': proxy,
      '/hubs': { ...proxy, ws: true },
    },
  },
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test/setup.ts'],
    css: false,
  },
})
