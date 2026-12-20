"""Regenerate the Finder layout with ds-store==1.3.1 only when changing the design.

The checked-in file lets CI build disk images without Finder, Automation
permissions or a Python dependency.
"""
from pathlib import Path
from ds_store import DSStore

with DSStore.open(str(Path(__file__).with_name("FinderLayout.dsstore")), "w+") as layout:
    layout["."]["vSrn"] = ("long", 1)
    layout["."]["vstl"] = ("type", b"icnv")
    layout["."]["bwsp"] = dict(
        WindowBounds="{{200, 160}, {560, 280}}",
        ShowSidebar=False, ShowToolbar=False, ShowStatusBar=False,
        ShowPathbar=False, ShowTabView=False, ContainerShowSidebar=False,
    )
    layout["."]["icvp"] = dict(
        viewOptionsVersion=1, arrangeBy="none", backgroundType=0,
        iconSize=112.0, textSize=13.0, gridSpacing=100.0,
        gridOffsetX=0.0, gridOffsetY=0.0, scrollPositionX=0.0,
        scrollPositionY=0.0, showIconPreview=True, showItemInfo=False,
        labelOnBottom=True,
    )
    layout["Watch Together.app"]["Iloc"] = (145, 120)
    layout["Applications"]["Iloc"] = (415, 120)
