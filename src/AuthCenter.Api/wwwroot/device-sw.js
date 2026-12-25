// Receives the push of a sign-in on a linked phone. The push only wakes the phone up: what is
// being approved, and by whom, is asked to the server by the page.
self.addEventListener("install", event => event.waitUntil(self.skipWaiting()));
self.addEventListener("activate", event => event.waitUntil(self.clients.claim()));

self.addEventListener("push", event => {
  let application = "";
  try { application = event.data.json().application; } catch { /* The notification is shown anyway. */ }
  const name = typeof application === "string" && application ? application : "tu cuenta";
  event.waitUntil(Promise.all([
    // One tag: a newer request takes the place of the one before it, which no longer works.
    self.registration.showNotification("¿Estás iniciando sesión?", {
      body: `Alguien está entrando a ${name}. Toca para responder.`,
      tag: "sign-in",
      renotify: true,
      requireInteraction: true,
      icon: "/assets/icon-192.png"
    }),
    openPages().then(pages => pages.forEach(page => page.postMessage("sign-in")))
  ]));
});

self.addEventListener("notificationclick", event => {
  event.notification.close();
  event.waitUntil(openPages().then(([page]) => page ? page.focus() : self.clients.openWindow("/device")));
});

async function openPages() {
  const windows = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
  return windows.filter(window => new URL(window.url).pathname === "/device");
}
