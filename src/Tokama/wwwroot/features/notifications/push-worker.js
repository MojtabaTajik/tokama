// The service worker of web push: it shows the notification and opens Today on a tap. It handles no request and keeps
// no copy of anything. Its scope is its own folder, so it controls no page.
// The message has the shape of Apple's declarative push, which iOS reads without this script.
self.addEventListener('push', (event) => {
  let message;
  try {
    message = event.data?.json().notification;
  } catch { /* not JSON: a push must show something, or the browser takes the permission away */ }
  event.waitUntil(self.registration.showNotification(message?.title ?? 'Your digest is ready', {
    body: message?.body,
    tag: message?.tag,
    data: message?.navigate,
    icon: '/_content/Tokama/shared/apple-touch-icon.png',
  }));
});

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  // Only this Tokama is opened, whatever address the message names.
  const url = new URL(event.notification.data ?? '/today', self.location.origin);
  event.waitUntil(self.clients.openWindow(url.origin === self.location.origin ? url.href : `${self.location.origin}/today`));
});
