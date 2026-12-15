import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// Build output goes into the server's wwwroot, which is embedded into the single-file exe.
export default defineConfig({
  plugins: [react()],
  build: { outDir: '../server/wwwroot', emptyOutDir: true },
  server: { proxy: { '/api': 'http://127.0.0.1:5199', '/hubs': { target: 'http://127.0.0.1:5199', ws: true } } },
})
