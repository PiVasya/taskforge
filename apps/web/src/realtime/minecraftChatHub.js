import * as signalR from '@microsoft/signalr';
import { BROWSER_REQUEST_HEADERS } from '../auth/cookieSession';
import { registerAuthenticatedConnection, unregisterAuthenticatedConnection } from './connectionRegistry';
import { instrumentSignalRConnection } from '../devtools/frontendDiagnostics';

export function subscribeMinecraftChat({ onMessage, onStatus, onSync }) {
  const hub = instrumentSignalRConnection(new signalR.HubConnectionBuilder()
    .withUrl('/hubs/minecraft-chat', { withCredentials: true, headers: BROWSER_REQUEST_HEADERS })
    .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
    .configureLogging(signalR.LogLevel.Warning)
    .build(), 'minecraft-chat');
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
