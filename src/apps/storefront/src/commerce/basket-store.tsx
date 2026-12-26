"use client";

import { createContext, type ReactNode, useContext, useState } from "react";
import { createStore, useStore } from "zustand";
import type { BasketView } from "./contracts";

// Each session and tenant gets its own instance. Never persist basket data across sign-ins.
export function createBasketStore() {
  return createStore<{
    basket: BasketView | null;
    confirm: (basket: BasketView) => void;
  }>((set) => ({
    basket: null,
    confirm: (basket) =>
      set((state) =>
        state.basket && state.basket.revision >= basket.revision ? state : { basket },
      ),
  }));
}

const BasketContext = createContext<ReturnType<typeof createBasketStore> | null>(null);

export function BasketProvider({ children }: { children: ReactNode }) {
  const [store] = useState(createBasketStore);
  return <BasketContext.Provider value={store}>{children}</BasketContext.Provider>;
}

export function useBasketStore() {
  const context = useContext(BasketContext);
  const [store] = useState(() => context ?? createBasketStore());
  return useStore(store);
}
