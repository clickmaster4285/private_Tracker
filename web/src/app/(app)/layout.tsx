"use client";

import AppLayout from "@/components/layout/AppLayout";
import ProtectedRoute from "@/components/layout/ProtectedRoute";
import RouteGuard from "@/components/layout/RouteGuard";
import { CiisSyncWatcher } from "@/components/employees/CiisSyncBanner";

export default function DashboardLayout({
  children,
}: {
  children: React.ReactNode;
}) {
  return (
    <ProtectedRoute>
      <CiisSyncWatcher />
      <AppLayout>
        <RouteGuard>{children}</RouteGuard>
      </AppLayout>
    </ProtectedRoute>
  );
}
