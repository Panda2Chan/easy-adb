import type { InstalledApp } from "./bridge";

const ICON = /^data:image\/(?:png|jpeg|webp);base64,[A-Za-z0-9+/=]+$/;

export function appTitle(app: Pick<InstalledApp, "packageName" | "label">) {
  const label = app.label?.trim();
  return label || app.packageName;
}

export function safeIcon(value?: string | null) {
  return value && value.length <= 350_000 && ICON.test(value) ? value : null;
}

export function markColor(packageName: string) {
  const tones = ["#245c45", "#1f4d6e", "#6a4a2f", "#5a3d66", "#3f5344"];
  let hash = 0;
  for (const ch of packageName) hash = (hash * 33 + ch.charCodeAt(0)) >>> 0;
  return tones[hash % tones.length];
}
