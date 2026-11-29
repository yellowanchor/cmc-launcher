import { clsx, type ClassValue } from 'clsx'
import { twMerge } from 'tailwind-merge'

/**
 * Join class names and let later Tailwind utilities win.
 *
 * `cn('px-2', active && 'px-4')` → `px-4`, which is what we want when a base
 * style and a conditional override live in the same element.
 */
export function cn(...inputs: ClassValue[]): string {
  return twMerge(clsx(inputs))
}
