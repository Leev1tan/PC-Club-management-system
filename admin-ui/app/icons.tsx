import {
  Ban, CalendarDays, CircleArrowUp, CircleCheck, CircleStop, ClipboardList, Coins, CreditCard, CupSoda, Download, EyeOff, Gamepad2,
  Gift, Hourglass, KeyRound, LayoutDashboard, Lock, LockOpen, LogOut, Map as MapIcon, Medal, Menu, Monitor, Moon, Package, Pause, Play, Plus,
  Power, Printer, ReceiptText, RefreshCw, RotateCw, ScrollText, Search, Settings, ShoppingCart, Shuffle, Sun, Ticket, Timer,
  TrendingUp, TriangleAlert, Trophy, Undo2, User, UserCog, Users, WifiOff, Zap, type LucideIcon,
} from 'lucide-react';

/**
 * The icons of the admin UI (UX review open 7): SVG from the lucide-react package (ISC licence, bundled at build time, no
 * CDN), so they look the same on every computer; the emoji of earlier versions were boxes without an emoji font. An icon
 * is decoration: it has aria-hidden, and the button or the text next to it carries the name. The icons take the text
 * colour (currentColor), so every theme and mode colours them.
 */
const icons = {
  dashboard: LayoutDashboard, map: MapIcon, sessions: Timer, reservations: CalendarDays, events: Trophy, pos: ShoppingCart, orders: CupSoda,
  shift: ReceiptText, stock: Package, devices: Monitor, users: Users, tariffs: Coins, games: Gamepad2, accounts: KeyRound, analytics: TrendingUp,
  audit: ScrollText, staff: UserCog, settings: Settings,
  price: Coins, free: CircleCheck, check: CircleCheck, sleep: Moon, pause: Pause, play: Play, transfer: Shuffle, reboot: RotateCw, power: Power,
  wake: Zap, processes: ClipboardList, lock: Lock, unlock: LockOpen, logoff: LogOut, revoke: Ban, key: KeyRound, warning: TriangleAlert,
  pending: Hourglass, ticket: Ticket, gift: Gift, user: User, search: Search, print: Printer, sun: Sun, moon: Moon, winner: Medal,
  offline: WifiOff, upgrade: CircleArrowUp, card: CreditCard, hidden: EyeOff, stop: CircleStop, refresh: RefreshCw, download: Download, add: Plus, more: Menu, undo: Undo2,
} satisfies Record<string, LucideIcon>;

export type IconName = keyof typeof icons;

/** An icon in the size of the text around it (1.1em), or of the given size in pixels. */
export function Icon({ name, size, className }: { name: IconName; size?: number; className?: string }) {
  const Svg = icons[name];
  return <Svg aria-hidden="true" focusable="false" className={`icon ${className ?? ''}`} width={size ?? '1.1em'} height={size ?? '1.1em'} strokeWidth={2} />;
}
