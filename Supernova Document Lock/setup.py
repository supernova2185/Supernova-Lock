"""
Supernova Document Lock — 注册工具
用法: 以管理员身份运行
    python setup.py install
    python setup.py uninstall
"""

import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))


def main():
    if len(sys.argv) < 2:
        print("用法: python setup.py [install|uninstall]")
        sys.exit(1)

    action = sys.argv[1].lower()

    if action == 'install':
        from src.registry import register
        register()
    elif action == 'uninstall':
        from src.registry import unregister
        unregister()
    else:
        print(f"未知操作: {action}")


if __name__ == '__main__':
    main()
