import react from "@vitejs/plugin-react";
import { defineConfig, type Plugin } from "vite";

const base = "/empresas/";
const entry = "organizations.html";

/** The development server answers navigations with index.html, the console's document. */
const panelDocument: Plugin = {
  name: "panel-document",
  configureServer(server) {
    server.middlewares.use((request, _response, next) => {
      const path = request.url?.split("?")[0] ?? "";
      if (path.startsWith(base) && !path.includes(".") && request.headers.accept?.includes("text/html")) request.url = base + entry;
      next();
    });
  }
};

/** The organizations panel: the second frontend of this project, made with the console's components. */
export default defineConfig({
  base,
  // Its own cache: with a shared one, each development server deletes the other's prepared dependencies.
  cacheDir: "node_modules/.vite-organizations",
  plugins: [react(), panelDocument],
  build: {
    outDir: "dist-organizations",
    emptyOutDir: true,
    assetsDir: "assets",
    rollupOptions: { input: entry }
  },
  server: {
    port: 5175,
    proxy: {
      "/api": "https://localhost:7001",
      "/ui-api": "https://localhost:7001",
      "/login": "https://localhost:7001",
      "/portal": "https://localhost:7001"
    }
  }
});
