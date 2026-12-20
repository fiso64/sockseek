export const systemTabs = ['status', 'shares', 'cleanup'] as const;
export type SystemTab = typeof systemTabs[number];
