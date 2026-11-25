'use client';

import ProtectedRoute from '@/components/layout/ProtectedRoute';
import RouteGuard from '@/components/layout/RouteGuard';

/** Full-screen shell for the control room (no app sidebar). Auth + RBAC still apply. */
export default function ControlRoomLayout({ children }: { children: React.ReactNode }) {
  return (
    <ProtectedRoute>
      <RouteGuard>
        <div className="h-screen w-screen overflow-hidden bg-background">{children}</div>
      </RouteGuard>
    </ProtectedRoute>
  );
}
