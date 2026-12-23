// Virtualized table: small-caps heads, rules at 13%, one line per row (46 px; `grow` lets a row take more), no zebra; hover 6% warm, selected 12%.
// A sorted head shows a small gold diamond beside the word. Numbers right-aligned (use `align: "right"`).
import { useVirtualizer } from "@tanstack/react-virtual";
import { useLayoutEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from "react";
import { useT } from "../i18n";

export interface Column<R> {
  key: string;
  header: ReactNode;
  /** CSS grid track, default `minmax(0, 1fr)` (e.g. "120px", "2fr"), or "content": as wide as the widest of its head and
   *  the rows shown. (The head and each row are grids of their own, so CSS's `max-content` would not line them up.) */
  width?: string;
  align?: "left" | "right";
  render?: (row: R, index: number) => ReactNode;
  /** Makes the header clickable; ascending comparator. */
  sort?: (a: R, b: R) => number;
}

export interface TableProps<R> {
  columns: Column<R>[];
  rows: R[];
  rowKey: (row: R, index: number) => string;
  /** Default 46. */
  rowHeight?: number;
  /** A row takes its content's height, at least `rowHeight`. */
  grow?: boolean;
  /** Fixed body height; default: fits the rows up to maxHeight. */
  height?: number;
  /** Default 520. */
  maxHeight?: number;
  /** Fill the space the parent gives it and scroll inside (lists scroll inside the sheet). */
  fill?: boolean;
  /** For columns with least widths: where the box is narrower, the head and the rows scroll sideways as one. */
  scrollX?: boolean;
  onRowClick?: (row: R) => void;
  selectedKey?: string | null;
  /** Extra class per row ("fresh": a new row arrives flushed with ember). */
  rowClass?: (row: R) => string | undefined;
  empty?: ReactNode;
  "aria-label"?: string;
}

/** The widths of the cells marked `data-fit="<column>"` under `root`: per column the widest of their `.k-fit` contents,
 *  measured again when one changes. A column only grows while it is shown, so measuring can't chase itself: the virtual
 *  rows come and go, and a column that shrank without them would grow with them again, render after render. */
export function useContentWidths(root: RefObject<HTMLElement | null>): Record<string, number> {
  const [widths, setWidths] = useState<Record<string, number>>({});
  const widest = useRef<Record<string, number>>({});
  useLayoutEffect(() => {
    const cells = [...(root.current?.querySelectorAll<HTMLElement>("[data-fit] > .k-fit") ?? [])];
    if (!cells.length) return;
    const measure = () => {
      let grew = false;
      for (const el of cells) {
        const key = el.parentElement!.dataset.fit!;
        // offsetWidth: a running transform does not change it; one more, as it is rounded
        if (el.offsetWidth > (widest.current[key] ?? 0)) { widest.current[key] = el.offsetWidth + 1; grew = true; }
      }
      if (grew) setWidths({ ...widest.current });
    };
    measure();
    if (typeof ResizeObserver === "undefined") return;
    const watch = new ResizeObserver(measure);
    for (const el of cells) watch.observe(el);
    return () => watch.disconnect();
  });
  return widths;
}

export function Table<R>({
  columns, rows, rowKey, rowHeight = 46, grow, height, maxHeight = 520, fill, scrollX, onRowClick, selectedKey, rowClass, empty, ...rest
}: TableProps<R>) {
  const t = useT();
  const scrollRef = useRef<HTMLDivElement>(null);
  const [sort, setSort] = useState<{ key: string; dir: 1 | -1 } | null>(null);
  const sorted = useMemo(() => {
    const col = sort && columns.find((c) => c.key === sort.key);
    if (!col?.sort) return rows;
    return [...rows].sort((a, b) => col.sort!(a, b) * sort!.dir);
  }, [rows, sort, columns]);
  const virt = useVirtualizer({ count: sorted.length, getScrollElement: () => scrollRef.current, estimateSize: () => rowHeight, overscan: 8,
    // (measured heights stay with their row when the list is sorted or filtered)
    ...(grow ? { getItemKey: (i: number) => rowKey(sorted[i], i) } : {}) });
  const box = useRef<HTMLDivElement>(null);
  const fit = useContentWidths(box);
  const template = columns.map((c) => (c.width === "content" ? (fit[c.key] ? `${fit[c.key]}px` : "max-content") : c.width ?? "minmax(0, 1fr)")).join(" ");
  const bodyHeight = fill ? undefined : height ?? Math.min(maxHeight, Math.max(sorted.length, 1) * rowHeight);
  const sized = (c: Column<R>, content: ReactNode) => (c.width === "content" ? <div className="k-fit">{content}</div> : content);
  // the rows' box has a scrollbar: the head of a sideways table leaves the same room, so that both are one width
  const tall = bodyHeight !== undefined && sorted.length * rowHeight > bodyHeight;
  // Enter and Space open the row only when the row itself has focus: a button or field inside it keeps its own keys
  const keyNav = (e: React.KeyboardEvent, row: R) => {
    if (e.target !== e.currentTarget) return;
    if (onRowClick && (e.key === "Enter" || e.key === " ")) { e.preventDefault(); onRowClick(row); }
  };

  return (
    <div ref={box} className={"k-table" + (fill ? " k-table-fill" : "") + (scrollX ? " k-table-x" : "") + (tall ? " k-table-tall" : "")} role="table"
      aria-label={rest["aria-label"]} aria-rowcount={sorted.length}>
      <div className="k-table-head" role="row" style={{ gridTemplateColumns: template }}>
        {columns.map((c) => (
          <div key={c.key} role="columnheader" className={"k-table-cell" + (c.align === "right" ? " right" : "")} data-fit={c.width === "content" ? c.key : undefined}
            aria-sort={sort?.key === c.key ? (sort.dir === 1 ? "ascending" : "descending") : undefined}>
            {sized(c, c.sort ? (
              <button type="button" onClick={() => setSort((s) => (s?.key === c.key ? (s.dir === 1 ? { key: c.key, dir: -1 } : null) : { key: c.key, dir: 1 }))}>
                {c.header}
                {sort?.key === c.key && <i className="k-dia" aria-hidden title={sort.dir === 1 ? t("ui.table.ascending") : t("ui.table.descending")} />}
              </button>
            ) : c.header)}
          </div>
        ))}
      </div>
      {sorted.length === 0 ? (
        <div className="k-table-empty">{empty ?? <span className="k-empty-title">{t("ui.table.empty")}</span>}</div>
      ) : (
        <div ref={scrollRef} className="k-table-scroll" style={{ height: bodyHeight }}>
          <div style={{ height: virt.getTotalSize(), position: "relative" }}>
            {virt.getVirtualItems().map((v) => {
              const row = sorted[v.index];
              const key = rowKey(row, v.index);
              return (
                <div key={key} role="row" aria-rowindex={v.index + 1} tabIndex={onRowClick ? 0 : undefined} aria-selected={onRowClick ? selectedKey === key : undefined}
                  className={"k-table-row" + (onRowClick ? " clickable" : "") + (selectedKey === key ? " selected" : "") + (rowClass?.(row) ? ` ${rowClass(row)}` : "")}
                  data-index={grow ? v.index : undefined} ref={grow ? virt.measureElement : undefined}
                  style={{ gridTemplateColumns: template, ...(grow ? { minHeight: rowHeight } : { height: rowHeight }), transform: `translateY(${v.start}px)` }}
                  onClick={onRowClick ? () => onRowClick(row) : undefined} onKeyDown={(e) => keyNav(e, row)}>
                  {columns.map((c) => (
                    <div key={c.key} role="cell" className={"k-table-cell" + (c.align === "right" ? " right" : "")} data-fit={c.width === "content" ? c.key : undefined}>
                      {sized(c, c.render ? c.render(row, v.index) : String((row as Record<string, unknown>)[c.key] ?? ""))}
                    </div>
                  ))}
                </div>
              );
            })}
          </div>
        </div>
      )}
    </div>
  );
}

/** A name with its id beside it, on one line. */
export function NameId({ name, id, dim }: { name: ReactNode; id?: ReactNode; dim?: boolean }) {
  return (
    <span className="k-name-id" style={dim ? { opacity: 0.6 } : undefined}>
      <span>{name}</span>
      {id !== undefined && id !== null && id !== name && <span className="k-mono">{id}</span>}
    </span>
  );
}
