"""
右键菜单注册
"""

import os
import sys
import winreg


def _get_main_py_path():
    """获取 main.py 的绝对路径"""
    src_dir = os.path.dirname(os.path.abspath(__file__))
    project_dir = os.path.dirname(src_dir)
    return os.path.join(project_dir, 'main.py')


def _get_cmd():
    """生成右键菜单的命令"""
    if getattr(sys, 'frozen', False):
        return f'"{sys.executable}"'
    else:
        python = sys.executable
        main_py = _get_main_py_path()
        return f'"{python}" "{main_py}"'


def register():
    cmd = _get_cmd()

    # ── 所有文件 → 加锁 ──
    for base_key in ['*\\shell', 'Directory\\shell']:
        with winreg.CreateKeyEx(
            winreg.HKEY_CLASSES_ROOT,
            f'{base_key}\\SupernovaLock', 0, winreg.KEY_WRITE
        ) as key:
            winreg.SetValueEx(key, '', 0, winreg.REG_SZ, '🔒 Supernova 加锁')
            winreg.SetValueEx(key, 'Icon', 0, winreg.REG_SZ, 'shell32.dll,48')

        with winreg.CreateKeyEx(
            winreg.HKEY_CLASSES_ROOT,
            f'{base_key}\\SupernovaLock\\command', 0, winreg.KEY_WRITE
        ) as key:
            winreg.SetValueEx(key, '', 0, winreg.REG_SZ, f'{cmd} lock "%1"')

    # ── .snlock 文件 → 解锁 ──
    with winreg.CreateKeyEx(
        winreg.HKEY_CLASSES_ROOT,
        '.snlock\\shell\\SupernovaUnlock', 0, winreg.KEY_WRITE
    ) as key:
        winreg.SetValueEx(key, '', 0, winreg.REG_SZ, '🔓 Supernova 解锁编辑')
        winreg.SetValueEx(key, 'Icon', 0, winreg.REG_SZ, 'shell32.dll,45')

    with winreg.CreateKeyEx(
        winreg.HKEY_CLASSES_ROOT,
        '.snlock\\shell\\SupernovaUnlock\\command', 0, winreg.KEY_WRITE
    ) as key:
        winreg.SetValueEx(key, '', 0, winreg.REG_SZ, f'{cmd} unlock "%1"')

    print("✅ Supernova Document Lock 右键菜单注册成功！")


def unregister():
    keys = [
        '*\\shell\\SupernovaLock\\command',
        '*\\shell\\SupernovaLock',
        'Directory\\shell\\SupernovaLock\\command',
        'Directory\\shell\\SupernovaLock',
        '.snlock\\shell\\SupernovaUnlock\\command',
        '.snlock\\shell\\SupernovaUnlock',
    ]
    for key_path in keys:
        try:
            winreg.DeleteKey(winreg.HKEY_CLASSES_ROOT, key_path)
        except FileNotFoundError:
            pass
    print("✅ Supernova Document Lock 右键菜单已移除")
