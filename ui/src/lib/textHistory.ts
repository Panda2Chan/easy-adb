const KEY = "easy-adb.sent-texts";
const MAX = 10;

export function readSentTexts() {
  try {
    const raw = JSON.parse(localStorage.getItem(KEY) || "[]");
    if (!Array.isArray(raw)) return [];
    return raw
      .filter((item) => typeof item === "string" && item.length > 0 && item.length <= 512)
      .slice(0, MAX);
  } catch {
    return [];
  }
}

export function rememberSentText(text: string, current = readSentTexts()) {
  const next = [text, ...current.filter((item) => item !== text)].slice(0, MAX);
  try {
    localStorage.setItem(KEY, JSON.stringify(next));
  } catch {
    // 存储不可用时仍保留本次内存记录。
  }
  return next;
}
