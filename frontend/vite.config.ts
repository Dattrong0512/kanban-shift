/// <reference types="vitest/config" />
import { defineConfig, type ProxyOptions } from 'vite'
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

export default defineConfig({
  plugins: [react(), tailwindcss()],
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
