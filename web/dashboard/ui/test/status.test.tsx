import { describe as group, expect, it } from "vitest";
import { render, screen } from "@testing-library/react";
import { Units } from "@/screens/StatusScreen";
import type { StatusUnit } from "@/api/types";

const bot = (name: string, extra: Partial<StatusUnit> = {}): StatusUnit =>
  ({ name, kind: "bot", state: "running", since_utc: "2026-12-01 15:39:00", build: `${name}-c886717`, last_log_utc: "2026-12-01 15:39:44", errors_today: 0, warnings_today: 0, ...extra }) as StatusUnit;

group("Status: a bot's broker connection (dashboard.md §2.6)", () => {
  it("separates running from working: a bot up but off the broker says so, loudly", () => {
    // The six-day case of issue #3: systemd said running, the page said running, nothing reached the broker.
    render(<Units units={[bot("Scout", { connection: "down", down_since_utc: "2026-11-24 14:48:12" })]} zone="utc" />);

    expect(screen.getByText("no connection since 24 Nov 14:48")).toBeTruthy();
    expect(screen.getByText("✕ no broker connection")).toBeTruthy();
  });

  it("says connected when the bot has a connection, with no alarm", () => {
    render(<Units units={[bot("TM", { connection: "up" })]} zone="utc" />);

    expect(screen.getByText("connected")).toBeTruthy();
    expect(screen.queryByText("✕ no broker connection")).toBeNull();
  });

  it("claims nothing when no bot reports a connection", () => {
    render(<Units units={[bot("Audit Bot", { state: "stopped", connection: null })]} zone="utc" />);

    expect(screen.getByText("—")).toBeTruthy();
    expect(screen.queryByText("connected")).toBeNull();
    expect(screen.queryByText("✕ no broker connection")).toBeNull();
  });
});
