import { ThemeSwitcher as AppearanceMenu } from "../../account/components/ThemeSwitcher";
import { useI18n } from "../i18n";
import type { KcContext } from "../KcContext";

export function ThemeSwitcher({ kcContext }: { kcContext: KcContext }) {
    const { i18n } = useI18n({ kcContext });
    return <AppearanceMenu languageTag={i18n.currentLanguage.languageTag} />;
}
