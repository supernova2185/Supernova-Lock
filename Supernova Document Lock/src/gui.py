"""
界面：密码输入窗口 + 编辑监控窗口
"""

import os
import tkinter as tk
from tkinter import messagebox


# ═══════════════════════════════════════
#  密码输入窗口
# ═══════════════════════════════════════

class PasswordDialog:
    def __init__(self, filepath, mode='lock'):
        self.filepath = filepath
        self.mode = mode
        self.password = None

        self.root = tk.Tk()
        self.root.title('Supernova Document Lock')
        self.root.geometry('420x280')
        self.root.resizable(False, False)
        self.root.configure(bg='#0d1117')

        self._build()
        self._center()
        self.root.mainloop()

    def _center(self):
        self.root.update_idletasks()
        x = (self.root.winfo_screenwidth() - 420) // 2
        y = (self.root.winfo_screenheight() - 280) // 2
        self.root.geometry(f'+{x}+{y}')

    def _build(self):
        from src.crypto import get_original_name

        icon = '🔒' if self.mode == 'lock' else '🔓'
        title_text = '加锁' if self.mode == 'lock' else '解锁编辑'

        # 标题
        tk.Label(
            self.root, text=f'SUPERNOVA',
            font=('Consolas', 20, 'bold'),
            fg='#58a6ff', bg='#0d1117'
        ).pack(pady=(28, 0))

        tk.Label(
            self.root, text=f'{icon} {title_text}',
            font=('Microsoft YaHei', 11),
            fg='#8b949e', bg='#0d1117'
        ).pack(pady=(2, 0))

        # 文件名
        name = os.path.basename(self.filepath)
        if self.mode == 'unlock':
            name = get_original_name(self.filepath)
        tk.Label(
            self.root, text=f'📄 {name}',
            font=('Microsoft YaHei', 9), fg='#484f58', bg='#0d1117'
        ).pack()

        # 密码框
        pf = tk.Frame(self.root, bg='#0d1117')
        pf.pack(pady=(20, 0), padx=40, fill='x')

        tk.Label(
            pf, text='输入密码', font=('Microsoft YaHei', 10),
            fg='#8b949e', bg='#0d1117', anchor='w'
        ).pack(fill='x')

        row = tk.Frame(pf, bg='#0d1117')
        row.pack(fill='x', pady=(6, 0))

        self.pw_var = tk.StringVar()
        self.entry = tk.Entry(
            row, textvariable=self.pw_var, show='●',
            font=('Consolas', 13), bg='#161b22', fg='#e6edf3',
            insertbackground='#e6edf3', relief='flat', bd=0
        )
        self.entry.pack(side='left', fill='x', expand=True, ipady=10, padx=(10, 0))
        self.entry.focus_set()

        self.showing = False
        self.eye = tk.Button(
            row, text='👁', font=(10), bg='#161b22', fg='#8b949e',
            relief='flat', bd=0, cursor='hand2',
            command=self._toggle_eye, padx=10
        )
        self.eye.pack(side='right')

        # 底线
        tk.Frame(pf, bg='#1f6feb', height=2).pack(fill='x')

        # 按钮
        bf = tk.Frame(self.root, bg='#0d1117')
        bf.pack(pady=(24, 0), padx=40, fill='x')

        tk.Button(
            bf, text='取消', font=('Microsoft YaHei', 10),
            bg='#21262d', fg='#c9d1d9', relief='flat', padx=24, pady=8,
            cursor='hand2', command=self._cancel
        ).pack(side='right', padx=(8, 0))

        btn_color = '#da3633' if self.mode == 'lock' else '#1f6feb'
        tk.Button(
            bf, text=title_text, font=('Microsoft YaHei', 10, 'bold'),
            bg=btn_color, fg='#fff', relief='flat', padx=24, pady=8,
            cursor='hand2', command=self._confirm
        ).pack(side='right')

        self.entry.bind('<Return>', lambda e: self._confirm())
        self.root.bind('<Escape>', lambda e: self._cancel())

    def _toggle_eye(self):
        self.showing = not self.showing
        self.entry.config(show='' if self.showing else '●')
        self.eye.config(text='🙈' if self.showing else '👁')

    def _confirm(self):
        pw = self.pw_var.get()
        if not pw:
            messagebox.showwarning('提示', '请输入密码')
            return
        self.password = pw
        self.root.destroy()

    def _cancel(self):
        self.root.destroy()


# ═══════════════════════════════════════
#  编辑监控窗口
# ═══════════════════════════════════════

class EditorWindow:
    def __init__(self, locked_path, temp_path, password):
        self.locked_path = locked_path
        self.temp_path = temp_path
        self.password = password

        self.root = tk.Tk()
        self.root.title('Supernova Document Lock — 编辑中')
        self.root.geometry('440x240')
        self.root.resizable(False, False)
        self.root.configure(bg='#0d1117')

        self._build()
        self._center()
        self._open_file()
        self.root.protocol('WM_DELETE_WINDOW', self._on_close)
        self.root.mainloop()

    def _center(self):
        self.root.update_idletasks()
        x = (self.root.winfo_screenwidth() - 440) // 2
        y = (self.root.winfo_screenheight() - 240) // 2
        self.root.geometry(f'+{x}+{y}')

    def _build(self):
        from src.crypto import get_original_name

        tk.Label(
            self.root, text='SUPERNOVA2185 create',
            font=('Consolas', 20, 'bold'),
            fg='#58a6ff', bg='#0d1117'
        ).pack(pady=(28, 0))

        tk.Label(
            self.root, text='🔓 文件已解锁',
            font=('Microsoft YaHei', 11),
            fg='#8b949e', bg='#0d1117'
        ).pack()

        original = get_original_name(self.locked_path)
        tk.Label(
            self.root, text=f'📄 {original}',
            font=('Microsoft YaHei', 9), fg='#484f58', bg='#0d1117'
        ).pack()

        # 状态
        sf = tk.Frame(self.root, bg='#0d1117')
        sf.pack(pady=(18, 0))

        self.dot = tk.Label(sf, text='●', font=(12), fg='#3fb950', bg='#0d1117')
        self.dot.pack(side='left', padx=(0, 6))

        self.status = tk.Label(
            sf, text='正在编辑中...  关闭此窗口自动重新加锁',
            font=('Microsoft YaHei', 9), fg='#8b949e', bg='#0d1117'
        )
        self.status.pack(side='left')

        # 按钮
        bf = tk.Frame(self.root, bg='#0d1117')
        bf.pack(pady=(22, 0), padx=40, fill='x')

        tk.Button(
            bf, text='丢弃修改', font=('Microsoft YaHei', 10),
            bg='#21262d', fg='#c9d1d9', relief='flat', padx=20, pady=8,
            cursor='hand2', command=self._discard
        ).pack(side='right', padx=(8, 0))

        tk.Button(
            bf, text='🔒 保存并加锁', font=('Microsoft YaHei', 10, 'bold'),
            bg='#da3633', fg='#fff', relief='flat', padx=20, pady=8,
            cursor='hand2', command=self._relock
        ).pack(side='right')

    def _open_file(self):
        try:
            os.startfile(self.temp_path)
        except Exception as e:
            messagebox.showerror('错误', f'无法打开文件:\n{e}')

    def _set_status(self, text, color='#3fb950'):
        self.dot.config(fg=color)
        self.status.config(text=text)
        self.root.update()

    def _relock(self):
        from src.crypto import encrypt_file
        try:
            self._set_status('正在重新加密...', '#d29922')
            encrypt_file(self.temp_path, self.password)
            new_locked = self.temp_path + '.snlock'
            os.replace(new_locked, self.locked_path)
            if os.path.exists(self.temp_path):
                os.remove(self.temp_path)
            self._set_status('已加锁 ✓', '#3fb950')
            self.root.after(600, self.root.destroy)
        except Exception as e:
            self._set_status('加锁失败', '#da3633')
            messagebox.showerror('错误', f'加锁失败:\n{e}')

    def _discard(self):
        try:
            if os.path.exists(self.temp_path):
                os.remove(self.temp_path)
        except Exception:
            pass
        self.root.destroy()

    def _on_close(self):
        self._relock()
