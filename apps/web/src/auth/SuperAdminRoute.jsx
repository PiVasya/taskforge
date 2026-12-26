import React from 'react';
import { Navigate, Outlet, useLocation } from 'react-router-dom';
import { useRoleFlags } from '../contexts/EditorModeContext';

export default function SuperAdminRoute() {
  const { hasRole } = useRoleFlags();
  const location = useLocation();

  if (!hasRole('SuperAdmin')) {
    return <Navigate to="/courses" replace state={{ from: location }} />;
  }
  return <Outlet />;
}
