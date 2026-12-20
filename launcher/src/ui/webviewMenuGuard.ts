// main.tsx's first import. Modules run in import order, so this capture listener is on the window before the app, the
// browser mock, the router or a language chunk loads, and it stays when a later module fails to load.
import { suppressWebviewMenu } from "./menuLogic";

window.addEventListener("contextmenu", e => suppressWebviewMenu(e, import.meta.env.DEV), true);
