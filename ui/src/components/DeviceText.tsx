import { useRef, useState } from "react";
import { Copy, Send } from "lucide-react";
import { type Bridge, errorText } from "@/lib/bridge";
import { readSentTexts, rememberSentText } from "@/lib/textHistory";
import { Button } from "./ui/button";

export function DeviceText({
  bridge,
  serial,
  name,
}: {
  bridge: Bridge;
  serial: string;
  name: string;
}) {
  const [text, setText] = useState(""),
    [message, setMessage] = useState(""),
    [busy, setBusy] = useState(false),
    [history, setHistory] = useState(readSentTexts),
    [copied, setCopied] = useState("");
  const sending = useRef(false);
  async function send() {
    if (sending.current || !text.length) return;
    sending.current = true;
    setBusy(true);
    setMessage("");
    try {
      await bridge.request("sendText", { serial, text });
      setHistory(rememberSentText(text));
      setMessage(`已向 ${name} 发送文本`);
    } catch (err) {
      setMessage(errorText(err));
    } finally {
      sending.current = false;
      setBusy(false);
    }
  }
  async function copy(value: string) {
    try {
      if (navigator.clipboard?.writeText) await navigator.clipboard.writeText(value);
      else {
        const area = document.createElement("textarea");
        area.value = value;
        area.setAttribute("readonly", "");
        area.style.position = "fixed";
        area.style.left = "-9999px";
        document.body.append(area);
        area.select();
        const ok = document.execCommand("copy");
        area.remove();
        if (!ok) throw new Error("复制失败");
      }
      setCopied(value);
      setMessage("已复制到剪贴板");
    } catch (err) {
      setMessage(errorText(err));
    }
  }
  return (
    <section className="grid min-w-0 items-start gap-4 font-sans text-sm text-foreground md:grid-cols-[minmax(0,1fr)_16rem]">
      <div className="grid min-w-0 gap-3">
        <label htmlFor="device-text" className="text-xl leading-6 font-semibold wrap-anywhere">
          输入到 {name}
        </label>
        <p id="device-text-help" className="text-xs text-muted-foreground">
          先在设备上选中输入框。可发送英文、数字、空格和半角标点，最多 512 字符。
        </p>
        <textarea
          id="device-text"
          aria-describedby="device-text-help"
          rows={3}
          maxLength={512}
          value={text}
          disabled={busy}
          onChange={(e) => {
            setText(e.target.value);
            setMessage("");
          }}
          className="w-full rounded-md border border-input bg-background px-3 py-2 font-sans text-sm text-foreground outline-none placeholder:text-muted-foreground focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 disabled:opacity-50"
          placeholder="输入网址、英文搜索词或登录名"
        />
        <Button className="justify-self-start" disabled={busy || !text.length} onClick={send}>
          <Send />
          {busy ? "发送中…" : "发送文本"}
        </Button>
        <p role="status" className="wrap-anywhere text-xs text-muted-foreground empty:sr-only">
          {message}
        </p>
      </div>
      <aside aria-label="最近发送" className="grid min-w-0 content-start gap-2 rounded-xl border border-border bg-background p-3">
        <h3 className="text-sm font-semibold">最近发送</h3>
        {history.length === 0 ? (
          <p className="text-xs text-muted-foreground">发送成功后会留在这里，最多 10 条。</p>
        ) : (
          <ul className="grid gap-2">
            {history.map((item) => (
              <li key={item} className="grid grid-cols-[minmax(0,1fr)_auto] items-start gap-2">
                <p className="line-clamp-3 wrap-anywhere text-xs" title={item}>{item}</p>
                <Button type="button" variant="outline" size="sm" onClick={() => copy(item)}>
                  <Copy aria-hidden />
                  {copied === item ? "已复制" : "复制"}
                </Button>
              </li>
            ))}
          </ul>
        )}
      </aside>
    </section>
  );
}
