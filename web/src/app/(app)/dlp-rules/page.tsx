import { redirect } from 'next/navigation';

// /dlp-rules was removed: every switch now lives in Settings → Runtime Policies
// (old page in git history, branch sohaib3).
export default function RemovedPage() {
  redirect('/settings/tracking');
}
