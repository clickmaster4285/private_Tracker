import type { Metadata } from 'next';
import { APP_SHORT_NAME } from '@/config';
import ProtectedRoute from '@/components/layout/ProtectedRoute';

export const metadata: Metadata = {
  title: `${APP_SHORT_NAME} Releases`,
  description: `Download ${APP_SHORT_NAME} Windows and Linux desktop installers. Browse release notes for every published version.`,
  // Gated behind admin login — do not index.
  robots: { index: false, follow: false },
};

// The human-facing release browser requires an admin login. This does NOT affect
// the fleet auto-updater, which downloads straight from the public API
// (GET /api/v1/releases + /downloads/:assetId) with no login.
export default function ReleasesLayout({ children }: { children: React.ReactNode }) {
  return <ProtectedRoute>{children}</ProtectedRoute>;
}
