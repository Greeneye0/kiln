# kiln.creature_control: the creature control broker, kiln-creature-control.dll (19d §4.3; 19d-pets adds its native
# sources to this same target).
kiln_service(creature-control control.cpp flight.cpp flight_attitude.cpp flight_contact.cpp ground.cpp ground_jump.cpp ground_pivot.cpp inject.cpp lease.cpp mover.cpp program.cpp quarantine.cpp registry.cpp types_guard.cpp
              pets_safety.cpp pets_service.cpp)
# tools/deploy-server.sh builds each service as kiln-<folder name>: the folder is creature_control, the DLL keeps the
# name of the contract.
add_custom_target(kiln-creature_control)
add_dependencies(kiln-creature_control kiln-creature-control)
