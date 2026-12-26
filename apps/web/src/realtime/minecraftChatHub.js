import * as signalR from '@microsoft/signalr';
import { BROWSER_REQUEST_HEADERS } from '../auth/cookieSession';
import { registerAuthenticatedConnection, unregisterAuthenticatedConnection } from './connectionRegistry';
import { instrumentSignalRConnection } from '../devtools/frontendDiagnostics';

// Keep the previous singleton entry points for consumers that still use them.
let singleton = null;
let singletonStart = null;

function build() {
  return instrumentSignalRConnection(new signalR.HubConnectionBuilder()
    .withUrl('/hubs/minecraft-chat', { withCredentials: true, headers: BROWSER_REQUEST_HEADERS })
    .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
    .configureLogging(signalR.LogLevel.Warning)
    .build(), 'minecraft-chat');
}

export function getMinecraftChatHub() {
  if (singleton) return singleton;
  const current = build();
  singleton = current;
  current.onclose(() => { if (singleton === current) singletonStart = null; });
  registerAuthenticatedConnection(current, () => {
    if (singleton === current) { singleton = null; singletonStart = null; }
  });
  return current;
}

export async function ensureMinecraftChatHubStarted() {
  const connection = getMinecraftChatHub();
  if (connection.state === signalR.HubConnectionState.Connected) return connection;
  if (!singletonStart) {
    singletonStart = connection.start().catch(error => {
      if (singleton === connection) singletonStart = null;
      throw error;
    });
  }
  await singletonStart;
  return connection;
}

export function subscribeMinecraftChat({ onMessage, onStatus, onSync }) {
  const hub = build();
  let disposed = false;
  let retry = null;
  let delay = 2000;

  function retryLater() {
    if (disposed || retry !== null) return;
    onStatus('offline');
    retry = setTimeout(connect, delay);
    delay = Math.min(delay * 2, 30000);
  }

  async function connect() {
    clearTimeout(retry);
    retry = null;
    if (disposed) return;
    try {
      if (hub.state === signalR.HubConnectionState.Disconnected) await hub.start();
      if (disposed || hub.state !== signalR.HubConnectionState.Connected) return;
      await hub.invoke('JoinChat');
      if (disposed || hub.state !== signalR.HubConnectionState.Connected) return;
      delay = 2000;
      onStatus('live');
      onSync();
    } catch {
      retryLater();
    }
  }

  function dispose() {
    disposed = true;
    clearTimeout(retry);
    hub.off('ReceiveMessage', onMessage);
    unregisterAuthenticatedConnection(hub);
  }

  hub.on('ReceiveMessage', onMessage);
  hub.onreconnecting(() => { if (!disposed) onStatus('offline'); });
  hub.onreconnected(connect);
  hub.onclose(retryLater);
  registerAuthenticatedConnection(hub, dispose);
  connect();
  return () => {
    dispose();
    hub.stop().catch(() => {});
  };
}
