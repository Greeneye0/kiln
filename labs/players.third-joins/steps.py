# SPDX-License-Identifier: MIT
"""Two bots are put from place to place, one hop every 1.2 s each, over about 2 km of the map: the hops of the Riders lab in which nobody got in."""
import time

FROM = [(4120.6, 824.65, 3221.9), (4120.6, 824.65, 3161.9), (4120.6, 824.65, 3101.9), (4120.6, 824.65, 3041.9), (3910.6, 824.65, 3251.9),
        (4120.6, 824.65, 3461.9), (4330.6, 824.65, 3251.9), (3973.6, 824.65, 3104.9), (3704.2, 905.0, 1171.0), (4267.6, 824.65, 3104.9),
        (4120.6, 824.65, 3011.9), (3880.6, 824.65, 3251.9), (4120.6, 824.65, 3491.9), (4360.6, 824.65, 3251.9), (3952.6, 824.65, 3083.9)]


def tour(lab, who, other, seconds):
    two, hops, end = (who, lab.player(other)), 0, time.monotonic() + seconds
    while time.monotonic() < end:
        for i, p in enumerate(two):
            p.bot.move_to(*FROM[(hops + 7 * i) % len(FROM)])
        hops += 1
        lab.turn(1.2)
    return dict(hops=hops)
