// ./mock.ts for a build that installs no mod updates (vite.config.ts puts this in its place).
import type * as On from "./mock";

export const installMockHandlers: typeof On.installMockHandlers = () => ({});
