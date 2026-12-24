"""
Supernova Document Lock
用法:
    main.py lock   "文件路径"
    main.py unlock "文件路径"
    main.py install
    main.py uninstall
"""

import os
import sys

# 确保能导入 src 包
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))


def main():
    if len(sys.argv) < 2:
        show_help()
        return

    action = sys.argv[1].lower()

    if action == 'install':
        from src.registry import register
        register()

    elif action == 'uninstall':
        from src.registry import unregister
        unregister()

    elif action == 'lock':
        if len(sys.argv) < 3:
            print("用法: main.py lock <文件路径>")
            return
        do_lock(sys.argv[2])

    elif action == 'unlock':
        if len(sys.argv) < 3:
            print("用法: main.py unlock <文件路径>")
            return
        do_unlock(sys.argv[2])

    else:
        show_help()


def show_help():
    print("""
╔═══════════════════════════════════════════╗
║       Supernova Document Lock             ║
╠═══════════════════════════════════════════╣
║  main.py lock   "文件路径"    加锁        ║
║  main.py unlock "文件路径"    解锁编辑    ║
║  main.py install             注册右键菜单 ║
║  main.py uninstall           移除右键菜单 ║
╚═══════════════════════════════════════════╝
""".strip())


def do_lock(filepath):
    from src.crypto import encrypt_file, is_locked_file
    from src.gui import PasswordDialog

    if is_locked_file(filepath):
        print("⚠️  文件已经加锁")
        return

    dlg = PasswordDialog(filepath, mode='lock')
    if dlg.password is None:
        return

    try:
        locked = encrypt_file(filepath, dlg.password)
        os.remove(filepath)
        print(f"✅ 已加锁: {os.path.basename(locked)}")
    except Exception as e:
        print(f"❌ 加密失败: {e}")


def do_unlock(filepath):
    from src.crypto import decrypt_file, is_locked_file
    from src.gui import PasswordDialog, EditorWindow

    if not is_locked_file(filepath):
        print("⚠️  不是 Supernova 加密文件")
        return

    dlg = PasswordDialog(filepath, mode='unlock')
    if dlg.password is None:
        return

    try:
        temp_path = decrypt_file(filepath, dlg.password)
        EditorWindow(filepath, temp_path, dlg.password)
    except ValueError as e:
        print(f"❌ {e}")
    except Exception as e:
        print(f"❌ 解密失败: {e}")


if __name__ == '__main__':
    try:
        main()
    except Exception as e:
        input(f"错误: {e}\n按回车关闭...")
