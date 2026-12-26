import { Languages } from "lucide-react";
import { Button } from "@/components/ui/button";
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { accountControlLabels } from "../../../../account-presentation";
import { useI18n } from "../i18n";
import type { KcContext } from "../KcContext";

export function LanguageSwitcher({ kcContext }: { kcContext: KcContext }) {
    const { i18n: { enabledLanguages, currentLanguage } } = useI18n({ kcContext });
    if (enabledLanguages.length < 2) return null;
    const active = currentLanguage.languageTag;

    return (
        <DropdownMenu>
            <DropdownMenuTrigger asChild>
                <Button variant="ghost" size="icon" className="h-9 w-9" aria-label={accountControlLabels(active).languageSelect}>
                    <Languages className="h-4 w-4" />
                </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent side="top" align="center" className="max-h-[300px] overflow-y-auto">
                {enabledLanguages.map(({ languageTag, label, href }) => (
                    <DropdownMenuItem key={languageTag} asChild>
                        <a href={href} lang={languageTag} aria-current={active === languageTag ? "true" : undefined}>
                            {label}
                            {active === languageTag && <span className="ml-auto" aria-hidden="true">&#10003;</span>}
                        </a>
                    </DropdownMenuItem>
                ))}
            </DropdownMenuContent>
        </DropdownMenu>
    );
}
