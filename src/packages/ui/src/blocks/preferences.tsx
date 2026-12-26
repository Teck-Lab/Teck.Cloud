"use client";

import { MoonIcon, SunIcon } from "lucide-react";
import { useTransition } from "react";
import { Button } from "../components/button";
import { Select } from "../components/select";
import type { SharedMessages } from "../lib/preferences";

const languages = [
  { id: "en", name: "English" },
  { id: "da", name: "Dansk" },
];

function Flag({ language }: { language: string }) {
  const style = "size-6 rounded-sm";
  if (language === "da")
    return (
      <svg aria-hidden="true" className={style} viewBox="0 0 42 28">
        <path fill="#c8102e" d="M0 0h42v28H0z" />
        <path stroke="white" strokeWidth="4" d="M14 0v28M0 14h42" />
      </svg>
    );
  return (
    <svg aria-hidden="true" className={style} viewBox="0 0 60 40">
      <path fill="#012169" d="M0 0h60v40H0z" />
      <path stroke="white" strokeWidth="8" d="m0 0 60 40M60 0 0 40" />
      <path stroke="#c8102e" strokeWidth="3" d="m0 2 30 20m0-4 30 20M0 38l30-20m0 4L60 2" />
      <path stroke="white" strokeWidth="13" d="M30 0v40M0 20h60" />
      <path stroke="#c8102e" strokeWidth="8" d="M30 0v40M0 20h60" />
    </svg>
  );
}
interface PreferencesProps {
  locale: string;
  theme: "light" | "dark";
  labels: SharedMessages;
  save: (form: FormData) => Promise<void>;
}

export function Preferences({ locale, theme, labels, save }: PreferencesProps) {
  const [pending, startTransition] = useTransition();
  const next = theme === "dark" ? "light" : "dark";
  return (
    <div className="flex items-center gap-0.5">
      <Select
        aria-label={labels.language}
        className="w-auto"
        popupClassName="min-w-18"
        options={languages.map(({ id, name }) => ({
          value: id,
          label: (
            <>
              <Flag language={id} />
              <span lang={id} className="sr-only">
                {name}
              </span>
            </>
          ),
        }))}
        value={locale}
        disabled={pending}
        onValueChange={(lang) => {
          if (!lang || lang === locale) return;
          const data = new FormData();
          data.set("language", lang);
          startTransition(() => save(data));
        }}
      />
      <form action={save}>
        <Button
          type="submit"
          variant="ghost"
          size="icon"
          name="theme"
          value={next}
          aria-label={labels[next]}
          title={labels[next]}
        >
          {next === "dark" ? <MoonIcon aria-hidden="true" /> : <SunIcon aria-hidden="true" />}
        </Button>
      </form>
    </div>
  );
}
