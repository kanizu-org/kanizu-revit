import { defineConfig } from 'vitest/config'
import { svelte } from '@sveltejs/vite-plugin-svelte'
import { resolve } from 'path'

export default defineConfig({
  // The kit tests mount components, so .svelte files compile for the browser build of Svelte.
  plugins: [svelte()],
  test: {
    globals: true,
    environment: 'jsdom',
    // Vitest blanks CSS imports by default; the token test reads the token sheets and app.css as text.
    css: { include: [/src\/styles\/.*\.css/, /src\/app\.css/] }
  },
  // The mock bridge tests read UiLocalizer.cs from the sibling .NET project; the token test reads the
  // generated native tokens and the native files that paint with them.
  server: {
    fs: {
      allow: [
        resolve('.'),
        resolve('../RevitGeoSuite.SharedUI/Localization'),
        // Folders, not files: Vite checks a ?raw import against an allowed folder.
        resolve('../RevitGeoSuite.SharedUI/Shell'),
        resolve('../RevitGeoSuite.SharedUI/Theme'),
        resolve('../RevitGeoSuite.Shell'),
        resolve('../RevitGeoSuite.FloorPlanExport/StarterKit')
      ]
    }
  },
  resolve: {
    conditions: ['browser'],
    alias: {
      $lib: resolve('./src/lib')
    }
  }
})
