# Skill: drive the browser

KanbanShift runs the Playwright CLI for you. You control browser windows with the `qa_*` tools and nothing else. Each window is one application with one account, or a guest. Windows never share a sign-in.

## Look, then act
1. `qa_snapshot` lists what is on the page as text. Each element you can use has a short ref, for example `e12` or `f3e4`.
2. Pass that ref to `qa_click`, `qa_fill`, `qa_select`, `qa_check` or `qa_hover`.
3. Every action returns a new snapshot. Refs change when the page changes, so always use the newest ones.

## Tools
| Tool | Use |
|---|---|
| `qa_switch` | Go to another window, such as `W2`. The other windows keep their page and sign-in. |
| `qa_open` | Open a page of the app by its path, such as `/orders?open=1`. |
| `qa_back` | Go back one page. |
| `qa_snapshot` | Read the page again. |
| `qa_click`, `qa_hover` | Use the element with this ref. |
| `qa_fill` | Replace the text of a field. |
| `qa_fill_password` | Type the password of this window's account. You never see the password. |
| `qa_select` | Choose an option of a dropdown by its value or label. |
| `qa_check` | Turn a checkbox or radio button on or off. |
| `qa_press` | Press a key, such as `Enter`, `Tab`, `Escape` or `Control+A`. |
| `qa_dialog` | Answer a dialog that the page opened. |
| `qa_resize` | Change the window size, to test a small screen. |
| `qa_screenshot` | Save a picture. It returns a name that a bug report can use. |
| `qa_console` | Read warnings and errors of the page. |
| `qa_requests` | List the page's network requests and their status codes. |

## Limits
- Only the address of the window's application opens. Links to other sites, other ports and downloads fail. That is the test environment, not a bug.
- There is no shell, no JavaScript and no file upload. When a criterion needs one of them, mark it `notTested` and say why.
- If an element is missing, take one new snapshot before you decide that it does not exist.
