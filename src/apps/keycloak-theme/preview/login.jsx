import { createRoot } from "react-dom/client";
import { createKcPageStory } from "../src/vendor/keycloak-theme/login/KcPageStory";
import "../src/vendor/keycloak-theme/index.css";
import "@teck/styles/css";

const { KcPageStory } = createKcPageStory({ pageId: "login.ftl" });
document.title = "Login preview · Sample data";
document.addEventListener("submit", (event) => event.preventDefault(), true);
document.addEventListener(
  "click",
  (event) => {
    if (event.target.closest("a")) event.preventDefault();
  },
  true,
);
createRoot(document.getElementById("root")).render(
  <>
    <div
      role="note"
      style={{
        position: "fixed",
        zIndex: 10000,
        bottom: 8,
        left: 8,
        background: "#182331",
        color: "white",
        padding: "4px 10px",
        fontSize: 12,
        borderRadius: 6,
      }}
    >
      Preview only · Use sample data · Sign-in disabled
    </div>
    <KcPageStory
      kcContext={{
        realm: { name: "teck", displayName: "Teck.Cloud", displayNameHtml: "Teck.Cloud" },
        url: { resourcesPath: `${import.meta.env.BASE_URL}login/teck` },
      }}
    />
  </>,
);
