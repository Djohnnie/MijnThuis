Feature: Home Battery Management

The SolarEdge battery (DC coupled) and the Anker battery (AC coupled) work together without
charging each other: only one battery follows the grid meter at a time, the other one is held
or gets a fixed power setpoint. GRID_CHARGING_POWER is 2000W, the Anker battery can do 3500W
and the SolarEdge battery discharges up to 5000W.

Rule: Only one battery follows the grid meter when the house imports

Scenario: The SolarEdge battery powers the house while the Anker battery is held
	Given the SolarEdge battery is at 60%
	And the Anker battery is at 80%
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
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption

Scenario: Without a reachable Anker battery the SolarEdge battery keeps working on its own
	Given the SolarEdge battery is at 1%
	And the Anker battery is not available
	And the house uses 800W
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption
	And the SolarEdge battery should be "SelfConsumption"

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

Scenario: Surplus is exported when both batteries are full
	Given the SolarEdge battery is at 100%
	And the Anker battery is at 99%
	And the solar panels produce 3000W
	And the house uses 500W
	When the batteries are checked
	Then the mode should be AllFull
	And the SolarEdge battery should be "SelfConsumption"
	And the Anker battery should be "Hold"

Rule: Both batteries discharge together when the house needs more than 5kW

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

Rule: Grid charging fills the SolarEdge battery first, then the Anker battery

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

Scenario: A scheduled cheap period does not charge while the house uses 1000W or more
	Given the SolarEdge battery is at 40%
	And the Anker battery is at 40%
	And the house uses 1200W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked
	Then the mode should be SolarEdgeSelfConsumption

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
	And the Anker battery is at 40%
	And the house uses 300W
	And a scheduled cheap period ends in 30 minutes
	When the batteries are checked 13 times every 15 seconds
	Then the mode should be GridChargeSolarEdge
	When the batteries are checked 1 times every 15 seconds
	Then the mode should be GridChargeAnker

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
