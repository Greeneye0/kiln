// Buttons. Variants: primary (the hot ember fill, one per view; text #170803, never white), secondary (an edge),
// ghost (no edge), danger, danger-fill (enabled only after typing). "molten" is an old name for primary.
// Text first: a button with words shows no icon; icon-only buttons are IconButton (with a label).
import { forwardRef, type ButtonHTMLAttributes, type ReactNode } from "react";
import { useT } from "../i18n";
import { sparkGlimmer } from "./motion";

export type ButtonVariant = "primary" | "molten" | "secondary" | "ghost" | "danger" | "danger-fill";
export type ButtonSize = "s" | "m" | "l";

export interface ButtonProps extends ButtonHTMLAttributes<HTMLButtonElement> {
  variant?: ButtonVariant;
  /** s: 32 px (table toolbars), m: 38 px, l: 44 px. */
  size?: ButtonSize;
  /** Shown only when the button has no words (IconButton). */
  icon?: ReactNode;
  /** Shows a spinner and disables the button. */
  loading?: boolean;
}

export const Button = forwardRef<HTMLButtonElement, ButtonProps>(function Button(
  { variant = "secondary", size = "m", icon, loading, disabled, className, children, type = "button", onPointerEnter, onFocus, ...rest }, ref,
) {
  const v = variant === "molten" ? "primary" : variant;
  const cls = ["k-btn", v !== "secondary" && `k-btn-${v}`, size !== "m" && `k-btn-${size}`, className].filter(Boolean).join(" ");
  const words = children !== undefined && children !== null && children !== false && children !== "";
  const isDisabled = disabled || loading;
  const isPrimary = v === "primary" && !isDisabled;
  return (
    <button
      ref={ref}
      type={type}
      className={cls}
      disabled={isDisabled}
      aria-busy={loading || undefined}
      data-glimmer={isPrimary ? "" : undefined}
      onPointerEnter={(e) => {
        if (isPrimary && typeof document !== "undefined" && document.documentElement.dataset.look === "new") sparkGlimmer(e.currentTarget);
        onPointerEnter?.(e);
      }}
      onFocus={(e) => {
        if (isPrimary && typeof document !== "undefined" && document.documentElement.dataset.look === "new" && e.currentTarget.matches?.(":focus-visible")) sparkGlimmer(e.currentTarget);
        onFocus?.(e);
      }}
      {...rest}
    >
      {loading ? <Spinner /> : words ? null : icon}
      {children}
    </button>
  );
});

export interface IconButtonProps extends Omit<ButtonProps, "children"> {
  /** Accessible name, also the tooltip. */
  label: string;
}

export const IconButton = forwardRef<HTMLButtonElement, IconButtonProps>(function IconButton(
  { label, variant = "ghost", className, ...rest }, ref,
) {
  return <Button ref={ref} variant={variant} aria-label={label} title={label} className={["k-btn-icon", className].filter(Boolean).join(" ")} {...rest} />;
});

/** Only inside a busy button. */
export function Spinner({ size }: { size?: number }) {
  const t = useT();
  return <span className="k-spin" role="status" aria-label={t("ui.button.loading")} style={size ? { width: size, height: size } : undefined} />;
}
