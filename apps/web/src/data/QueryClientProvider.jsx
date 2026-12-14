import React, { createContext, useContext, useEffect, useMemo } from 'react';
import { useAuth } from '../auth/AuthContext';
import { QueryClient } from './queryClient';

const QueryClientContext = createContext(null);
QueryClientContext.displayName = 'QueryClientContext';

function getSessionKey(isAuthenticated, user) {
  if (!isAuthenticated) return 'public';
  return String(user?.id || user?.userId || user?.uuid || user?.login || 'authenticated');
}

function SessionQueryClientProvider({ children, user, uiSettings }) {
  // New private cache for every account. Seed it from the fresh session
  // response, not from localStorage or the previous account.
  const client = useMemo(() => {
    const next = new QueryClient();
    if (user) next.setQueryData(['profile', 'me'], user);
    if (user && uiSettings) next.setQueryData(['ui-settings', 'me'], uiSettings);
    return next;
    // Account changes remount this provider; do not overwrite local edits on refresh.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => () => client.clear(), [client]);

  return <QueryClientContext.Provider value={client}>{children}</QueryClientContext.Provider>;
}

export function QueryClientProvider({ children }) {
  const { isAuthenticated, user, uiSettings } = useAuth();
  const sessionKey = getSessionKey(isAuthenticated, user);
  return <SessionQueryClientProvider key={sessionKey} user={isAuthenticated ? user : null} uiSettings={uiSettings}>{children}</SessionQueryClientProvider>;
}

export function useQueryClient() {
  const client = useContext(QueryClientContext);
  if (!client) throw new Error('useQueryClient must be used inside QueryClientProvider');
  return client;
}
