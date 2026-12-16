"use client";

import { useEffect } from "react";
import { useRouter, usePathname } from "next/navigation";
import { useAuth } from "@/lib/auth";
import { usePermissions } from "@/lib/permissions";
import { Loader2 } from "lucide-react";
import { useSessionEvents } from "@/lib/useSessionEvents";
import AutoSignOut from "@/components/security/AutoSignOut";

interface ProtectedRouteProps {
  children: React.ReactNode;
  module?: string;
}

export default function ProtectedRoute({ children, module }: ProtectedRouteProps) {
  const { user, isLoading, isAuthenticated } = useAuth();
  const { canAccess } = usePermissions();
  const router = useRouter();
  const pathname = usePathname();
  // Instant logout when this session is ended elsewhere (admin, suspend, other tab).
  useSessionEvents(!isLoading && isAuthenticated);

  useEffect(() => {
    if (!isLoading && !isAuthenticated) {
      router.replace(`/login?redirect=${encodeURIComponent(pathname)}`);
    }
  }, [isLoading, isAuthenticated, router, pathname]);

  if (isLoading) {
    return (
      <div className="min-h-screen flex items-center justify-center bg-background">
        <div className="flex flex-col items-center gap-3">
          <Loader2 className="w-8 h-8 animate-spin text-primary" />
          <p className="text-sm text-muted-foreground">Verifying authentication...</p>
        </div>
      </div>
    );
  }

  if (!isAuthenticated || !user) {
    return null;
  }

  // Check module permission if specified
  if (module && !canAccess(user.role, module)) {
    return (
      <div className="min-h-screen flex items-center justify-center bg-background">
        <div className="text-center">
          <h2 className="text-xl font-display font-bold text-foreground mb-2">Access Denied</h2>
          <p className="text-muted-foreground text-sm">
            You do not have permission to access this page.
          </p>
        </div>
      </div>
    );
  }

  return (
    <>
      {/* Automatic sign-out: warning + countdown; the server enforces the limit. */}
      <AutoSignOut enabled />
      {children}
    </>
  );
}
