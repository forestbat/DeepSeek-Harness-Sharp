export async function writeFileAtomic(_path: string, _data: any): Promise<void> {
}

export async function withFileLock(_path: string, callback: () => any): Promise<any> {
  return await callback();
}
