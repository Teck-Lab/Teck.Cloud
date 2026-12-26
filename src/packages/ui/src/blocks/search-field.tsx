"use client";
import { SearchIcon } from "lucide-react";
import { type Ref, useRef, useState } from "react";
import { Badge } from "../components/badge";
import {
  Combobox,
  ComboboxContent,
  ComboboxEmpty,
  ComboboxInput,
  ComboboxItem,
  ComboboxList,
} from "../components/combobox";
import { InputGroupAddon } from "../components/input-group";
import { Kbd } from "../components/kbd";
import { SidebarMenuButton } from "../components/sidebar";

interface Entry {
  title: string;
  description: string;
  badge?: string;
}

export function SearchField<T extends Entry>({
  inputRef,
  onExpand,
  label,
  empty,
  search,
  onSelect,
}: {
  inputRef: Ref<HTMLInputElement>;
  onExpand?: () => void;
  label: string;
  empty: string;
  search: (value: string) => T[];
  onSelect: (item: T) => void;
}) {
  const anchor = useRef<HTMLDivElement>(null);
  const [value, setValue] = useState("");
  const items = search(value);
  if (onExpand)
    return (
      <SidebarMenuButton aria-label={label} tooltip={label} onClick={onExpand}>
        <SearchIcon aria-hidden="true" />
      </SidebarMenuButton>
    );
  return (
    <div ref={anchor} className="min-w-0">
      <Combobox
        items={items}
        filter={null}
        inputValue={value}
        value={null}
        itemToStringLabel={(item: T) => item.title}
        autoHighlight
        openOnInputClick
        onInputValueChange={(next, details) =>
          setValue(details.reason === "item-press" ? "" : next)
        }
        onValueChange={(item) => {
          if (item) {
            setValue("");
            onSelect(item);
          }
        }}
      >
        <ComboboxInput
          ref={inputRef}
          aria-label={label}
          placeholder={label}
          aria-keyshortcuts="Control+k Meta+k"
          showTrigger={false}
        >
          <InputGroupAddon>
            <SearchIcon aria-hidden="true" />
          </InputGroupAddon>
          <InputGroupAddon align="inline-end" className="hidden md:flex">
            <Kbd>Ctrl K</Kbd>
          </InputGroupAddon>
        </ComboboxInput>
        <ComboboxContent anchor={anchor}>
          <ComboboxEmpty>{empty}</ComboboxEmpty>
          <ComboboxList>
            {(item: T) => (
              <ComboboxItem key={item.title} value={item}>
                <div className="flex-1">
                  <p className="font-medium">{item.title}</p>
                  <p className="text-xs text-muted-foreground">{item.description}</p>
                </div>
                {item.badge && <Badge variant="outline">{item.badge}</Badge>}
              </ComboboxItem>
            )}
          </ComboboxList>
        </ComboboxContent>
      </Combobox>
    </div>
  );
}
