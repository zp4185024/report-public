import { describe, expect, it } from 'vitest';
import type { IWorkbookData } from '@univerjs/presets';
import {
  normalizeUniverRuntimeNumber,
  normalizeWorkbookSnapshot,
} from './workbookSnapshot';

/**
 * 验证 workbook With Runtime Merge Coordinates 场景下的预期行为，并防止相关逻辑回归。
 * @returns 返回值与当前方法声明的类型及空值约束保持一致。
 */
function workbookWithRuntimeMergeCoordinates(): IWorkbookData {
  return {
    id: 'runtime-workbook',
    name: '运行时模板',
    sheetOrder: ['report-sheet'],
    sheets: {
      'report-sheet': {
        id: 'report-sheet',
        name: '报表',
        rowCount: 10,
        columnCount: 6,
        cellData: {},
        mergeData: [
          {
            startRow: '0',
            endRow: '0',
            startColumn: '0',
            endColumn: '5',
          },
          {
            startRow: 1,
            endRow: 1,
            startColumn: 0,
            endColumn: 1,
          },
        ],
      },
    },
  } as unknown as IWorkbookData;
}

/**
 * 验证 workbook With Runtime Layout Numbers 场景下的预期行为，并防止相关逻辑回归。
 * @returns 返回值与当前方法声明的类型及空值约束保持一致。
 */
function workbookWithRuntimeLayoutNumbers(): IWorkbookData {
  // 第一阶段：整理 workbookWithRuntimeLayoutNumbers 已计算的数据，并按方法契约返回最终结果。
  // 第一阶段：整理 workbookWithRuntimeLayoutNumbers 已计算的数据，并按方法契约返回最终结果。
  return {
    id: 'runtime-layout-workbook',
    rev: '2',
    name: '运行时布局模板',
    sheetOrder: ['report-sheet'],
    sheets: {
      'report-sheet': {
        id: 'report-sheet',
        name: '报表',
        hidden: '0',
        rowCount: '50',
        columnCount: '12',
        zoomRatio: '1',
        scrollTop: '0',
        scrollLeft: '0',
        defaultColumnWidth: '100',
        defaultRowHeight: '26',
        freeze: {
          xSplit: '0',
          ySplit: '5',
          startRow: '5',
          startColumn: '0',
        },
        rowData: {
          0: { h: '42', ah: '42', ia: '1', hd: '0' },
        },
        columnData: {
          0: { w: '70', hd: '0' },
        },
        rowHeader: { width: '46', hidden: '0' },
        columnHeader: { height: '24', hidden: '0' },
        showGridlines: '1',
        rightToLeft: '0',
        cellData: {
          0: { 0: { v: '001' } },
        },
        mergeData: [],
      },
    },
  } as unknown as IWorkbookData;
}

describe('normalizeWorkbookSnapshot', () => {
  it('converts Univer runtime merge coordinates to numbers without mutating the saved snapshot', () => {
    const snapshot = workbookWithRuntimeMergeCoordinates();

    const normalized = normalizeWorkbookSnapshot(snapshot);

    expect(normalized.sheets['report-sheet']?.mergeData).toEqual([
      { startRow: 0, endRow: 0, startColumn: 0, endColumn: 5 },
      { startRow: 1, endRow: 1, startColumn: 0, endColumn: 1 },
    ]);
    expect((snapshot.sheets['report-sheet']?.mergeData?.[0] as unknown as { startRow: unknown }).startRow)
      .toBe('0');
  });

  it('converts Univer runtime numeric strings while preserving real numbers', () => {
    expect(normalizeUniverRuntimeNumber('026', '明细模板行高度')).toBe(26);
    expect(normalizeUniverRuntimeNumber(12.5, '明细模板行高度')).toBe(12.5);
    expect(() => normalizeUniverRuntimeNumber('', '明细模板行高度'))
      .toThrow('明细模板行高度');
  });

  it('normalizes worksheet layout numbers without converting numeric-looking cell text', () => {
    const snapshot = workbookWithRuntimeLayoutNumbers();

    const normalized = normalizeWorkbookSnapshot(snapshot);
    const sheet = normalized.sheets['report-sheet'];

    expect(normalized.rev).toBe(2);
    expect(sheet).toMatchObject({
      hidden: 0,
      rowCount: 50,
      columnCount: 12,
      zoomRatio: 1,
      scrollTop: 0,
      scrollLeft: 0,
      defaultColumnWidth: 100,
      defaultRowHeight: 26,
      freeze: { xSplit: 0, ySplit: 5, startRow: 5, startColumn: 0 },
      rowData: { 0: { h: 42, ah: 42, ia: 1, hd: 0 } },
      columnData: { 0: { w: 70, hd: 0 } },
      rowHeader: { width: 46, hidden: 0 },
      columnHeader: { height: 24, hidden: 0 },
      showGridlines: 1,
      rightToLeft: 0,
    });
    expect(sheet?.cellData?.[0]?.[0]?.v).toBe('001');
    expect((snapshot.sheets['report-sheet']?.freeze as unknown as { ySplit: unknown }).ySplit)
      .toBe('5');
  });

  it('defaults unspecified text overflow to overflow while preserving explicit strategies', () => {
    const snapshot = workbookWithRuntimeLayoutNumbers();
    const runtimeSnapshot = snapshot as unknown as {
      styles: Record<string, Record<string, unknown>>;
    };
    runtimeSnapshot.styles = {
      missing: { fs: '12' },
      unspecified: { tb: '0' },
      nullValue: { tb: null },
      clip: { tb: 2 },
      wrap: { tb: '3' },
    };

    const normalized = normalizeWorkbookSnapshot(snapshot) as unknown as typeof runtimeSnapshot;

    expect(normalized.styles).toEqual({
      missing: { fs: 12, tb: 1 },
      unspecified: { tb: 1 },
      nullValue: { tb: 1 },
      clip: { tb: 2 },
      wrap: { tb: 3 },
    });
    expect(runtimeSnapshot.styles.missing).toEqual({ fs: '12' });
    expect(runtimeSnapshot.styles.unspecified).toEqual({ tb: '0' });
  });

  it('converts legacy string style numbers so zero text rotation is not rendered as rotated text', () => {
    const snapshot = workbookWithRuntimeLayoutNumbers();
    const runtimeSnapshot = snapshot as unknown as {
      styles: Record<string, Record<string, unknown>>;
    };
    // JNPF 迁移快照沿用 Univer 0.8 的写法：枚举和数值全是数字字符串，且把“未旋转”也写进 tr。
    runtimeSnapshot.styles = {
      header: {
        ff: 'Arial',
        fs: '12',
        it: '0',
        bl: '1',
        ul: { s: '0', cl: { rgb: 'rgb(50,54,57)' } },
        tr: { a: '0', v: '0' },
        td: '0',
        ht: '2',
        vt: '2',
        tb: '3',
        pd: { t: '0', b: '2', l: '2', r: '2' },
        bd: { t: { s: '1', cl: { rgb: '#000000' } } },
        bg: { rgb: 'rgb(255,255,255)' },
        n: { pattern: '#,##0.00' },
      },
      rotated: { tr: { a: '90', v: '1' } },
      verticalOnly: { tr: { a: '0' } },
    };

    const normalized = normalizeWorkbookSnapshot(snapshot) as unknown as typeof runtimeSnapshot;

    expect(normalized.styles).toEqual({
      header: {
        ff: 'Arial',
        fs: 12,
        it: 0,
        bl: 1,
        ul: { s: 0, cl: { rgb: 'rgb(50,54,57)' } },
        tr: { a: 0, v: 0 },
        td: 0,
        ht: 2,
        vt: 2,
        tb: 3,
        pd: { t: 0, b: 2, l: 2, r: 2 },
        bd: { t: { s: 1, cl: { rgb: '#000000' } } },
        bg: { rgb: 'rgb(255,255,255)' },
        n: { pattern: '#,##0.00' },
      },
      rotated: { tr: { a: 90, v: 1 }, tb: 1 },
      verticalOnly: { tr: { a: 0 }, tb: 1 },
    });
    expect(runtimeSnapshot.styles.header).toMatchObject({ fs: '12', tr: { a: '0', v: '0' } });
    expect(runtimeSnapshot.styles.rotated).toEqual({ tr: { a: '90', v: '1' } });
  });

  it('leaves non-numeric style values and unknown fields untouched', () => {
    const snapshot = workbookWithRuntimeLayoutNumbers();
    const runtimeSnapshot = snapshot as unknown as {
      styles: Record<string, Record<string, unknown>>;
    };
    runtimeSnapshot.styles = {
      odd: {
        ff: 'Arial',
        fs: '',
        ht: '  ',
        vt: 'middle',
        va: null,
        tr: { a: 'x', v: true },
        pd: { l: null, r: '2' },
        bd: { t: null, l: { s: 'thin' } },
        unknown: 'keep',
      },
    };

    const normalized = normalizeWorkbookSnapshot(snapshot) as unknown as typeof runtimeSnapshot;

    expect(normalized.styles).toEqual({
      odd: {
        ff: 'Arial',
        fs: '',
        ht: '  ',
        vt: 'middle',
        va: null,
        tr: { a: 'x', v: true },
        pd: { l: null, r: 2 },
        bd: { t: null, l: { s: 'thin' } },
        unknown: 'keep',
        tb: 1,
      },
    });
  });

  it('preserves Univer no-freeze sentinel values after cancelling frozen panes', () => {
    const snapshot = workbookWithRuntimeLayoutNumbers();
    snapshot.sheets['report-sheet']!.freeze = {
      xSplit: '0',
      ySplit: 0,
      startRow: '-1',
      startColumn: -1,
    } as unknown as NonNullable<typeof snapshot.sheets['report-sheet']>['freeze'];

    const normalized = normalizeWorkbookSnapshot(snapshot);

    expect(normalized.sheets['report-sheet']?.freeze).toEqual({
      xSplit: 0,
      ySplit: 0,
      startRow: -1,
      startColumn: -1,
    });
  });

  it('rejects negative freeze values other than the Univer no-freeze sentinel', () => {
    const snapshot = workbookWithRuntimeLayoutNumbers();
    snapshot.sheets['report-sheet']!.freeze = {
      xSplit: 0,
      ySplit: 0,
      startRow: -2,
      startColumn: -1,
    };

    expect(() => normalizeWorkbookSnapshot(snapshot))
      .toThrow("工作表 'report-sheet' 的冻结设置.startRow必须是 -1 或有效的非负整数。");
  });

  it('clears formula error caches without changing formulas or valid cached values', () => {
    const snapshot = workbookWithRuntimeLayoutNumbers();
    const sheet = snapshot.sheets['report-sheet'];
    sheet.cellData = {
      5: {
        4: { f: '=C6+D6', v: '#VALUE!', t: 1 },
        5: { f: '=AVERAGE(C6:D6)', v: '#DIV/0!', t: 1 },
        6: { f: '="正常"', v: '正常', t: 1 },
      },
    };

    const normalized = normalizeWorkbookSnapshot(snapshot);
    const cells = normalized.sheets['report-sheet']?.cellData?.[5];

    expect(cells?.[4]).toMatchObject({ f: '=C6+D6', v: 0, t: 2 });
    expect(cells?.[5]).toMatchObject({ f: '=AVERAGE(C6:D6)', v: 0, t: 2 });
    expect(cells?.[6]).toMatchObject({ f: '="正常"', v: '正常', t: 1 });
    expect(sheet.cellData?.[5]?.[4]?.v).toBe('#VALUE!');
  });
});
