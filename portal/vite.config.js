import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// Served by the Function App at /api/portal/ from TokenFunction/wwwroot/portal.
// In dev, /api/portal-api is proxied to the Function App (func start, port 7071) or PORTAL_API.
export default defineConfig({
  base: '/api/portal/',
  plugins: [react()],
  build: {
    outDir: '../azure-token-function/TokenFunction/wwwroot/portal',
    emptyOutDir: true,
  },
  server: {
    proxy: {
      '/api/portal-api': {
        target: process.env.PORTAL_API || 'http://localhost:7071',
        changeOrigin: true,
        secure: false,
      },
    },
  },
})
