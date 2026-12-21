import type { Metadata } from "next";
import {
  Alegreya_Sans, Exo_2, Fira_Sans, Fira_Sans_Extra_Condensed, Geologica, IBM_Plex_Mono, IBM_Plex_Sans, Inter, JetBrains_Mono, Manrope,
  Martian_Mono, Onest, Orbitron, PT_Sans, PT_Sans_Narrow, Press_Start_2P, Rubik,
} from "next/font/google";
import { themeBootScript } from "./theme-script";
import "./themes.css";
import "./globals.css";
import "./style-chrome.css";

// next/font downloads the fonts at build time and serves them from this app, so the browser never contacts Google at
// runtime (offline club LAN, public demo). Every family is under the SIL Open Font License and has Latin and Cyrillic
// letters, except Orbitron, which only draws the Latin wordmark "PC Club" of the Cyber theme. Only the fonts of the
// default theme are preloaded; the others load when a theme uses them (app/themes.css).
const exo2 = Exo_2({ variable: "--font-exo2", subsets: ["latin", "cyrillic"], display: "swap" });
const jetbrains = JetBrains_Mono({ variable: "--font-jetbrains", subsets: ["latin", "cyrillic"], display: "swap" });
const orbitron = Orbitron({ variable: "--font-orbitron", subsets: ["latin"], display: "swap", preload: false });
const inter = Inter({ variable: "--font-inter", subsets: ["latin", "cyrillic"], display: "swap", preload: false });
const plexSans = IBM_Plex_Sans({ variable: "--font-plex-sans", subsets: ["latin", "cyrillic"], weight: ["400", "500", "600", "700"], display: "swap", preload: false });
const plexMono = IBM_Plex_Mono({ variable: "--font-plex-mono", subsets: ["latin", "cyrillic"], weight: ["400", "500", "600"], display: "swap", preload: false });
const pressStart = Press_Start_2P({ variable: "--font-press-start", subsets: ["latin", "cyrillic"], weight: "400", display: "swap", preload: false });
const rubik = Rubik({ variable: "--font-rubik", subsets: ["latin", "cyrillic"], display: "swap", preload: false });

// Styles phase 1 (app/styles.json): the fonts of the six new styles, chosen in the mockups x/design3 and x/design4 because
// each one draws Ukrainian Cyrillic (Ґ Є І Ї) and the hryvnia sign U+20B4 itself and has tabular figures. All are under the
// SIL Open Font License 1.1. They load only when a style uses them (licences: docs/Themes.md). next/font ships every unicode range of a
// family; the ₴ sign sits in the latin-ext and cyrillic-ext ranges, so they are named here as well.
const geologica = Geologica({ variable: "--font-geologica", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], display: "swap", preload: false });
const firaCond = Fira_Sans_Extra_Condensed({ variable: "--font-fira-cond", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], weight: ["400", "500", "600"], display: "swap", preload: false });
const martian = Martian_Mono({ variable: "--font-martian", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], display: "swap", preload: false });
const alegreya = Alegreya_Sans({ variable: "--font-alegreya", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], weight: ["400", "500", "700"], display: "swap", preload: false });
const fira = Fira_Sans({ variable: "--font-fira", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], weight: ["400", "500", "600"], display: "swap", preload: false });
const onest = Onest({ variable: "--font-onest", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], display: "swap", preload: false });
const ptSans = PT_Sans({ variable: "--font-ptsans", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], weight: ["400", "700"], display: "swap", preload: false });
const ptNarrow = PT_Sans_Narrow({ variable: "--font-ptnarrow", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], weight: ["400", "700"], display: "swap", preload: false });

// Lanshift (/root/lanshift-design/DESIGN.md): Manrope 400/500/600 for the interface, JetBrains Mono 500 only for times,
// money and seat IDs. A second JetBrains Mono entry with the -ext ranges carries the ₴ sign; the entry above stays as it
// is for the four club themes. Both families: SIL OFL 1.1, Latin and Cyrillic.
const manrope = Manrope({ variable: "--font-manrope", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], weight: ["400", "500", "600"], display: "swap", preload: false });
const jetbrainsLs = JetBrains_Mono({ variable: "--font-jetbrains-ls", subsets: ["latin", "latin-ext", "cyrillic", "cyrillic-ext"], weight: ["500"], display: "swap", preload: false });

const fontVariables = [exo2, jetbrains, orbitron, inter, plexSans, plexMono, pressStart, rubik,
  geologica, firaCond, martian, alegreya, fira, onest, ptSans, ptNarrow, manrope, jetbrainsLs].map(f => f.variable).join(" ");

export const metadata: Metadata = {
  title: "Club Management System",
  description: "Admin dashboard for PC club device management, sessions, and monitoring",
};

export default function RootLayout({
  children,
}: Readonly<{
  children: React.ReactNode;
}>) {
  // data-theme and data-mode are set by the <head> script before the first paint (React must not undo them)
  return (
    <html lang="uk" className={fontVariables} suppressHydrationWarning>
      <head>
        <script dangerouslySetInnerHTML={{ __html: themeBootScript }} />
      </head>
      <body className="antialiased">
        {children}
      </body>
    </html>
  );
}
