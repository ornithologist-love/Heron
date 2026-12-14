/**
 * Re-export of the unified DockTree / Pane components for existing callers.
 */
export { DockTree as Workbench, Divider, type DockTreeProps as WorkbenchProps } from './dock/DockTree.tsx'
export { PaneView, PaneEmptyCards, zoneAt, type WorkbenchActions } from './dock/Pane.tsx'
