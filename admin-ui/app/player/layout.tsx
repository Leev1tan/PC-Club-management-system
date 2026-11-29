import type { Metadata } from "next";

export const metadata: Metadata = {
  title: "Мій рахунок · My account",
  description: "Players of the club see their balance, bonus, active packages, reservations and the account history (read only).",
};

export default function PlayerLayout({ children }: Readonly<{ children: React.ReactNode }>) {
  return children;
}
