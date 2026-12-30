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

type ModuleInfo = (id: string) => { isEntry: boolean; importers: readonly string[] } | null;

/** Whether the entry imports the module, on its own or through others, and not only when a page asks for it. */
function isInFirstLoad(id: string, moduleInfo: ModuleInfo, seen = new Set<string>()): boolean {
  if (seen.has(id)) return false;
  seen.add(id);
  const module = moduleInfo(id);
  return module !== null && (module.isEntry || module.importers.some((importer) => isInFirstLoad(importer, moduleInfo, seen)));
}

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
    rollupOptions: {
      input: entry,
      output: {
        // What several pages share goes in one chunk: in one for each module, small ones compress badly.
        codeSplitting: {
          groups: [{ name: (id, context) => isInFirstLoad(id, (other) => context.getModuleInfo(other)) ? null : "shared", minShareCount: 2, includeDependenciesRecursively: false }]
        }
      }
    }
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
