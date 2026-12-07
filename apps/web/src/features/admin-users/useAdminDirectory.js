import { useCallback, useEffect, useRef, useState } from 'react';
import { getAdminUsersPage } from '../../api/adminUsers';
import { handleApiError } from '../../utils/handleApiError';
import { createDirectorySession, emptyDirectory } from './directoryModel.mjs';

export default function useAdminDirectory(filters, revision, notify) {
  const [snapshot, setSnapshot] = useState(null);
  const notifyRef = useRef(notify);
  notifyRef.current = notify;
  const sessionRef = useRef(null);
  useEffect(() => {
    const publish = data => setSnapshot({ filters, revision, data });
    publish(emptyDirectory());
    const session = createDirectorySession({ filters, fetchPage: getAdminUsersPage, publish,
      onError: error => handleApiError(error, notifyRef.current, 'Не удалось загрузить пользователей') });
    sessionRef.current = session;
    const timer = setTimeout(session.next, 250);
    return () => { clearTimeout(timer); session.cancel(); sessionRef.current = null; };
  }, [filters, revision]);

  const data = snapshot?.filters === filters && snapshot?.revision === revision ? snapshot.data : emptyDirectory();
  // Keep the global summary stable during a filter change. It is not a count
  // of the current selection; the result count is shown separately.
  const summaryRef = useRef({ stats: null, roles: null });
  if (data.stats) summaryRef.current.stats = data.stats;
  if (data.roles) summaryRef.current.roles = data.roles;
  const loadMore = useCallback(() => sessionRef.current?.next(), []);
  return { ...data, stats: data.stats || summaryRef.current.stats,
    roles: data.roles || summaryRef.current.roles || ['User', 'Editor', 'Admin', 'SuperAdmin'], loadMore };
}
