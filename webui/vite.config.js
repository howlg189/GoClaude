import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  // Required: WebView2 serves the app from a virtual host
  // (https://appassets.example/), not from a domain root, so asset URLs
  // must be relative.
  base: './',
  build: {
    // The C# backend (app/) expects the built React app to land directly
    // in app/wwwroot. See docs/ipc-contract.md and plan section 7.
    outDir: '../app/wwwroot',
    emptyOutDir: true,
  },
})
