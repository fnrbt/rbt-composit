import { defineConfig } from 'tsup';

// ESM + CJS for bundler/npm consumers, plus an IIFE global (window.ComposiViewer)
// so a project can embed the viewer with a plain <script> tag.
export default defineConfig({
  entry: { index: 'src/index.ts' },
  format: ['esm', 'cjs', 'iife'],
  globalName: 'ComposiViewer',
  dts: true,
  sourcemap: true,
  clean: true,
  target: 'es2020',
  minify: false,
});
