export function compareUrl(repository: string, base: string, head: string): string {
  const params = new URLSearchParams({ repo: repository, base, head });
  return `/compare?${params.toString()}`;
}

export function openCompareWindow(repository: string, base: string, head: string): void {
  window.open(compareUrl(repository, base, head), '_blank', 'noopener');
}
