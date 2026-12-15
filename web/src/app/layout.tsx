import type { Metadata } from "next";
import "@/globals.css";
import { Providers } from "@/components/providers";
import { ReactScan } from "@/components/ReactScan";

export const metadata: Metadata = {
  title: "CAU Customs Alpha Unit (CIIS Monitoring)",
  description: "CAU Customs Alpha Unit security monitoring console. Powered by CIIS.",
  icons: {
    icon: "/favicon.ico",
  },
};

export default function RootLayout({
  children,
}: {
  children: React.ReactNode;
}) {
  return (
    <html lang="en">
      <head>
        <meta property="og:type" content="website" />
        <meta property="og:title" content="CAU Customs Alpha Unit (CIIS Monitoring)" />
        <meta property="og:description" content="CAU Customs Alpha Unit security monitoring console. Powered by CIIS." />
        <meta name="twitter:card" content="summary_large_image" />
        <meta name="twitter:title" content="CAU Customs Alpha Unit (CIIS Monitoring)" />
        <meta name="twitter:description" content="CAU Customs Alpha Unit security monitoring console. Powered by CIIS." />
        <link rel="icon" type="image/png" href="/ciis-logo.png" />
        <link rel="apple-touch-icon" href="/ciis-logo.png" />
      </head>
      {/* Browser extensions (e.g. ColorZilla `cz-shortcut-listen`) add attributes to <body>. */}
      <body suppressHydrationWarning>
        <ReactScan />
        <Providers>{children}</Providers>
      </body>
    </html>
  );
}
