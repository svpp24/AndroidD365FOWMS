import { existsSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import { powerApps } from '@microsoft/power-apps-vite/plugin'

// Microsoft's plugin prints the "Local Play" address and serves power.config.json. That file is made by
// `pa app init`, which needs an environment, so until it is there the app runs without the plugin.
const linked = existsSync(fileURLToPath(new URL('./power.config.json', import.meta.url)))

// VITE_DATA: mock (made-up data, the default) or connector (the middleware, through the Power Platform connector).
export default defineConfig({
  base: './', // Power Apps serves the files from an address of its own
  plugins: [react(), ...(linked ? [powerApps()] : [])],
})
