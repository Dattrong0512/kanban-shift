import type { MenuItemConstructorOptions } from 'electron'
import type { Language } from './contract'
import { translate, type TextKey } from './text'

export interface MenuOptions {
  mac: boolean
  packaged: boolean
  language: Language
}

// Electron names its roles only in English, so every entry gets its label here.
// The menu stays out of sight on Windows, but its shortcuts work. Ctrl+R and Ctrl+W are not among them: they belong to the terminal.
export function menuTemplate({ mac, packaged, language }: MenuOptions): MenuItemConstructorOptions[] {
  const label = (key: TextKey) => translate(language, key)
  const item = (role: MenuItemConstructorOptions['role'], key: TextKey): MenuItemConstructorOptions => ({ role, label: label(key) })
  const line: MenuItemConstructorOptions = { type: 'separator' }

  const view: MenuItemConstructorOptions = {
    label: label('menu.view'),
    submenu: [
      { ...item('reload', 'menu.reload'), accelerator: mac ? 'Cmd+R' : 'F5' },
      line,
      item('resetZoom', 'menu.resetZoom'),
      item('zoomIn', 'menu.zoomIn'),
      item('zoomOut', 'menu.zoomOut'),
      line,
      item('togglefullscreen', 'menu.fullScreen'),
      ...(packaged ? [] : [line, item('toggleDevTools', 'menu.devTools')])
    ]
  }
  if (!mac) {
    return [view]
  }

  return [
    {
      ...item('appMenu', 'menu.app'),
      submenu: [
        item('about', 'menu.about'),
        line,
        item('services', 'menu.services'),
        line,
        item('hide', 'menu.hide'),
        item('hideOthers', 'menu.hideOthers'),
        item('unhide', 'menu.unhide'),
        line,
        item('quit', 'menu.quit')
      ]
    },
    {
      ...item('editMenu', 'menu.edit'),
      submenu: [
        item('undo', 'menu.undo'),
        item('redo', 'menu.redo'),
        line,
        item('cut', 'menu.cut'),
        item('copy', 'menu.copy'),
        item('paste', 'menu.paste'),
        item('pasteAndMatchStyle', 'menu.pasteAndMatchStyle'),
        item('delete', 'menu.delete'),
        item('selectAll', 'menu.selectAll'),
        line,
        {
          label: label('menu.substitutions'),
          submenu: [
            item('showSubstitutions', 'menu.showSubstitutions'),
            line,
            item('toggleSmartQuotes', 'menu.smartQuotes'),
            item('toggleSmartDashes', 'menu.smartDashes'),
            item('toggleTextReplacement', 'menu.textReplacement')
          ]
        },
        { label: label('menu.speech'), submenu: [item('startSpeaking', 'menu.startSpeaking'), item('stopSpeaking', 'menu.stopSpeaking')] }
      ]
    },
    view,
    { ...item('windowMenu', 'menu.window'), submenu: [item('minimize', 'menu.minimize'), item('zoom', 'menu.zoom'), line, item('front', 'menu.front')] }
  ]
}
