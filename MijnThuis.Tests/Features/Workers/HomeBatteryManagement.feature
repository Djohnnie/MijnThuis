Feature: Home Battery Management

The SolarEdge battery (DC coupled) and the Anker battery (AC coupled) work together without
charging each other: only one battery follows the grid meter at a time, the other one is held
or gets a fixed power setpoint. GRID_CHARGING_POWER is 2000W, the Anker battery can do 3500W
and the SolarEdge battery discharges up to 5000W.

Rule: Only one battery follows the grid meter when the house imports

Scenario: The SolarEdge battery powers the house while the Anker battery is held
	Given the SolarEdge battery is at 80%
	And the Anker battery is at 60%
	And the house uses 800W
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Hold"

Scenario: An empty SolarEdge battery is held and the Anker battery takes over
	Given the SolarEdge battery is at 2%
	And the Anker battery is at 80%
	And the house uses 800W
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption
	And the SolarEdge battery should be "Hold"
	And the Anker battery should be "SelfConsumption"

Scenario: The Anker battery stays in charge until the SolarEdge battery is back at 10%
	Given the SolarEdge battery is at 2%
	And the Anker battery is at 80%
	And the house uses 800W
	And the batteries were checked
	And the SolarEdge battery is at 9%
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption
	Given the SolarEdge battery is at 10%
	And the Anker battery is at 8%
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption

Scenario: Without a reachable Anker battery the SolarEdge battery keeps working on its own
	Given the SolarEdge battery is at 1%
	And the Anker battery is not available
	And the house uses 800W
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	And the SolarEdge battery should be "SelfConsumption"

Scenario: An Anker battery at its reserve level is held and the SolarEdge battery takes over
	Given the SolarEdge battery is at 30%
	And the Anker battery is at 35%
	And the Anker battery can discharge at most 0W
	And the house uses 800W
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	And the Anker battery should be "Hold"

Scenario: An empty SolarEdge battery hands over to an Anker battery that can discharge again just above its reserve level
	Given the SolarEdge battery is at 10%
	And the Anker battery is at 5%
	And the Anker battery can discharge at most 0W
	And the house uses 2500W
	And the batteries were checked
	And the Anker battery is at 6%
	And the Anker battery can discharge at most 3500W
	When the batteries are checked 5 times every 15 seconds
	Then the mode should have been SolarEdgeSelfConsumption every time
	Given the SolarEdge battery is at 0%
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption
	And the SolarEdge battery should be "Hold"
	And the Anker battery should be "SelfConsumption"

Scenario: An Anker battery that just reached its reserve level is only retried after a minute
	Given the SolarEdge battery is at 0%
	And the Anker battery is at 5%
	And the Anker battery can discharge at most 0W
	And the house uses 2500W
	And the batteries were checked
	And the Anker battery can discharge at most 3500W
	When the batteries are checked 3 times every 15 seconds
	Then the mode should have been SolarEdgeSelfConsumption every time
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption

Scenario Outline: The Anker battery discharges down to the minimum level configured on the device
	Given the SolarEdge battery is at 0%
	And the Anker battery has a configured minimum level of <minimum>%
	And the Anker battery is at <level>%
	And the house uses 800W
	When the batteries are checked
	Then the mode should be <mode>

Examples:
	| minimum | level | mode                     |
	| 0       | 1     | AnkerSelfConsumption     |
	| 0       | 0     | SolarEdgeSelfConsumption |
	| 10      | 11    | AnkerSelfConsumption     |
	| 10      | 10    | SolarEdgeSelfConsumption |

Scenario: Two empty batteries leave the SolarEdge battery following the grid meter
	Given the SolarEdge battery is at 0%
	And the Anker battery is at 5%
	And the Anker battery can discharge at most 0W
	And the house uses 2500W
	When the batteries are checked 10 times every 15 seconds
	Then the mode should have been SolarEdgeSelfConsumption every time
	And the Anker battery should be "Hold"

Rule: Both batteries take turns discharging so their levels stay within 10% of each other

Scenario: The fullest battery starts discharging
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 80%
	And the house uses 800W
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption
	And the SolarEdge battery should be "Hold"
	And the Anker battery should be "SelfConsumption"

Scenario: The SolarEdge battery discharges until it is 10% below the Anker battery
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 70%
	And the house uses 800W
	And the batteries were checked
	And the SolarEdge battery is at 61%
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	Given the SolarEdge battery is at 60%
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption

Scenario: The Anker battery discharges until it is 10% below the SolarEdge battery
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 70%
	And the house uses 800W
	And the batteries were checked
	And the Anker battery is at 51%
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption
	Given the Anker battery is at 50%
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption

Scenario: The SolarEdge battery takes over when the house needs more than the Anker battery can deliver
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 70%
	And the house uses 4000W
	When the batteries are checked 2 times every 15 seconds
	Then the mode should have been AnkerSelfConsumption every time
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Hold"

Scenario: The Anker battery continues its turn once the house needs less than 3000W for 30 seconds
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 70%
	And the house uses 4000W
	And the batteries were checked 3 times every 15 seconds
	And the house uses 2900W
	When the batteries are checked 2 times every 15 seconds
	Then the mode should have been SolarEdgeSelfConsumption every time
	When the batteries are checked
	Then the mode should be AnkerSelfConsumption

Scenario: During a peak in the Anker battery's turn both batteries discharge together
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 70%
	And the house uses 7200W
	When the batteries are checked 3 times every 15 seconds
	Then the mode should be Peak
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Discharge 2200W"

Rule: Solar surplus charges the SolarEdge battery first, then the Anker battery

Scenario: Solar surplus goes to the SolarEdge battery while the Anker battery is held
	Given the SolarEdge battery is at 50%
	And the Anker battery is at 50%
	And the solar panels produce 3000W
	And the SolarEdge battery charges at 2500W
	And the house uses 500W
	When the batteries are checked
	Then the mode should be SurplusToSolarEdge
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Hold"

Scenario: A full SolarEdge battery is held and the Anker battery charges what would be exported
	Given the SolarEdge battery is at 99%
	And the Anker battery is at 50%
	And the solar panels produce 3000W
	And the Anker battery charges at 2000W
	And the house uses 500W
	When the batteries are checked
	Then the mode should be SurplusToAnker
	And the SolarEdge battery should be "Hold"
	And the Anker battery should be "Charge 2500W"

Scenario: The Anker battery never charges faster than its maximum power
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 50%
	And the solar panels produce 6000W
	And the house uses 500W
	When the batteries are checked
	Then the mode should be SurplusToAnker
	And the Anker battery should be "Charge 3500W"

Scenario: An Anker battery that cannot take any charge is not asked to charge the surplus
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 97%
	And the Anker battery can charge at most 0W
	And the solar panels produce 3000W
	And the house uses 500W
	When the batteries are checked
	Then the mode should be SurplusToAnker
	And the Anker battery should be "Hold"

Scenario: Surplus is exported when both batteries are full
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 99%
	And the solar panels produce 3000W
	And the house uses 500W
	When the batteries are checked
	Then the mode should be AllFull
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Hold"

Rule: Both batteries discharge together when the house needs more than the SolarEdge battery can deliver

Scenario: The maximum power reported by the SolarEdge battery decides when both batteries discharge
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 60%
	And the SolarEdge battery can discharge at most 4500W
	And the house uses 4900W
	When the batteries are checked 3 times every 15 seconds
	Then the mode should be Peak
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Discharge 400W"

Scenario: A load the SolarEdge battery can deliver on its own does not use the Anker battery
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 60%
	And the house uses 4900W
	When the batteries are checked 4 times every 15 seconds
	Then the mode should have been SolarEdgeSelfConsumption every time
	And the Anker battery should be "Hold"

Scenario: The sauna makes both batteries discharge after 30 seconds
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 60%
	And the house uses 7200W
	When the batteries are checked 3 times every 15 seconds
	Then the mode should be Peak
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Discharge 2200W"

Scenario: A short spike above 5kW does not trigger the peak mode
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 60%
	And the house uses 7200W
	When the batteries are checked 2 times every 15 seconds
	Then the mode should be SolarEdgeSelfConsumption

Scenario: The Anker battery discharges at most 3500W during a peak
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 60%
	And the house uses 10000W
	When the batteries are checked 3 times every 15 seconds
	Then the mode should be Peak
	And the Anker battery should be "Discharge 3500W"

Scenario: An empty Anker battery is not asked to discharge during a peak
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 5%
	And the Anker battery can discharge at most 0W
	And the house uses 7200W
	When the batteries are checked 3 times every 15 seconds
	Then the mode should be Peak
	And the Anker battery should be "Hold"

Scenario: The peak mode ends 30 seconds after the house uses less than 4500W
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 60%
	And the house uses 7200W
	And the batteries were checked 3 times every 15 seconds
	And the house uses 4000W
	When the batteries are checked 2 times every 15 seconds
	Then the mode should be Peak
	When the batteries are checked 1 times every 15 seconds
	Then the mode should be SolarEdgeSelfConsumption

Scenario: During a peak with an empty SolarEdge battery only the Anker battery helps
	Given the SolarEdge battery is at 1%
	And the Anker battery is at 60%
	And the house uses 7200W
	When the batteries are checked 3 times every 15 seconds
	Then the mode should be AnkerSelfConsumption

Rule: Grid charging charges one battery at a time and both take turns so their levels stay within 10% of each other

Scenario: A scheduled cheap period charges the SolarEdge battery and holds the Anker battery
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the house uses 300W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be GridChargeSolarEdge
	And the SolarEdge battery should be "Charge 1700W for 00:30"
	And the Anker battery should be "Hold"

Scenario: A full SolarEdge battery is held while the Anker battery charges from the grid
	Given the SolarEdge battery is at 99%
	And the Anker battery is at 40%
	And the house uses 300W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be GridChargeAnker
	And the SolarEdge battery should be "Hold"
	And the Anker battery should be "Charge 1700W"

Scenario: The emptiest battery is grid-charged first
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 40%
	And the house uses 300W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be GridChargeAnker
	And the SolarEdge battery should be "Hold"
	And the Anker battery should be "Charge 1700W"

Scenario: The SolarEdge battery is grid-charged until it is 10% above the Anker battery
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 45%
	And the house uses 300W
	And a scheduled cheap period ends in 60 minutes
	And the batteries were checked
	And the SolarEdge battery is at 54%
	When the batteries are checked
	Then the mode should be GridChargeSolarEdge
	Given the SolarEdge battery is at 55%
	When the batteries are checked
	Then the mode should be GridChargeAnker

Scenario: The Anker battery is grid-charged until it is 10% above the SolarEdge battery
	Given the SolarEdge battery is at 50%
	And the Anker battery is at 40%
	And the house uses 300W
	And a scheduled cheap period ends in 60 minutes
	And the batteries were checked
	And the Anker battery is at 59%
	When the batteries are checked
	Then the mode should be GridChargeAnker
	Given the Anker battery is at 60%
	When the batteries are checked
	Then the mode should be GridChargeSolarEdge

Scenario: The SolarEdge battery is grid-charged when the Anker battery cannot take any charge
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 40%
	And the Anker battery can charge at most 0W
	And the house uses 300W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be GridChargeSolarEdge
	And the Anker battery should be "Hold"

Scenario: Without balancing the SolarEdge battery is grid-charged first
	Given the battery balance step is 0%
	And the SolarEdge battery is at 60%
	And the Anker battery is at 40%
	And the house uses 300W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be GridChargeSolarEdge

Scenario: A scheduled cheap period does not charge while the house uses 1000W or more
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the house uses 1200W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption

Scenario: A paused scheduled cheap period only resumes when the house uses less than 800W for a minute
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And a scheduled cheap period ends in 60 minutes
	And the house uses 1200W
	And the batteries were checked
	And the house uses 900W
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	Given the house uses 700W
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	When the batteries are checked 3 times every 15 seconds
	Then the mode should be GridChargeSolarEdge

Scenario: The grid charging setpoint is rounded down so small load changes don't cause new commands
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the house uses 320W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the SolarEdge battery should be "Charge 1600W for 00:30"
	Given the house uses 390W
	When the batteries are checked
	Then the SolarEdge battery should be "Charge 1600W for 00:29"

Scenario: A scheduled cheap period with less than a minute left does not charge
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the house uses 300W
	And a scheduled cheap period ends in 0 minutes
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption

Scenario: Manual charging keeps the grid import at the requested power
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the house uses 1500W
	And manual grid charging is requested at 2000W for 60 minutes
	When the batteries are checked
	Then the mode should be GridChargeSolarEdge
	And the SolarEdge battery should be "Charge 500W for 01:00"

Scenario: Manual charging stops when both batteries are full
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 100%
	And the house uses 300W
	And manual grid charging is requested at 2000W for 60 minutes
	When the batteries are checked
	Then the mode should be AllFull
	And manual charging should be stopped

Scenario: A SolarEdge battery that stops accepting charge hands over to the Anker battery
	Given the SolarEdge battery is at 97%
	And the Anker battery is at 97%
	And the house uses 300W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked 13 times every 15 seconds
	Then the mode should be GridChargeSolarEdge
	When the batteries are checked 1 times every 15 seconds
	Then the mode should be GridChargeAnker

Scenario: A stalled SolarEdge battery stays handed over to the Anker battery, even far below 95%
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the Anker battery charges at 1500W
	And the house uses 300W
	And a scheduled cheap period ends in 60 minutes
	When the batteries are checked 14 times every 15 seconds
	Then the mode should be GridChargeAnker
	When the batteries are checked 20 times every 15 seconds
	Then the mode should have been GridChargeAnker every time

Scenario: The stalled latch is released when the grid charge request ends
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the Anker battery charges at 1500W
	And the house uses 300W
	And a scheduled cheap period ends in 60 minutes
	And the batteries were checked 14 times every 15 seconds
	And the scheduled cheap period has ended
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	Given a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be GridChargeSolarEdge

Scenario: A SolarEdge battery taking more than half of the commanded power is not stalled
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the SolarEdge battery charges at 1000W
	And the house uses 300W
	And a scheduled cheap period ends in 60 minutes
	When the batteries are checked 20 times every 15 seconds
	Then the mode should be GridChargeSolarEdge

Rule: Export is only limited when the injection price is negative and no battery can store the surplus

Scenario: Export is limited when both batteries are full and the injection price is negative
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 100%
	And the solar panels produce 3000W
	And the house uses 500W
	And the injection price is -2 cents
	When the batteries are checked 2 times every 15 seconds
	Then export should be limited

Scenario: Export is not limited while only the Anker battery can still store the surplus
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 50%
	And the solar panels produce 3000W
	And the house uses 500W
	And the injection price is -2 cents
	And export is limited
	When the batteries are checked 2 times every 15 seconds
	Then export should be reset
