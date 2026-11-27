import { defineConfig } from 'vite';
import tailwindcss from '@tailwindcss/vite';
import path from 'path';
import { fileURLToPath } from 'node:url';

const dirname = path.dirname(fileURLToPath(import.meta.url));

export default defineConfig({
  build: {
    outDir: path.resolve(dirname, '../../wwwroot/build'),
    emptyOutDir: true,
    lib: {
      entry: path.resolve(dirname, 'src/ts/main.ts'),
      // IIFE so the bundle loads as a classic script in the MAUI WebView
      // (ES modules are unreliable on the WebView's custom scheme).
      formats: ['iife'],
      name: 'CreatorFlowApp',
      fileName: () => 'assets/main.js'
    },
    rollupOptions: {
      // Bundle everything (incl. jquery) - no bare imports in the WebView.
      external: [],
      output: {
        assetFileNames: 'assets/styles.css'
      }
    }
  },
  plugins: [tailwindcss()]
});
