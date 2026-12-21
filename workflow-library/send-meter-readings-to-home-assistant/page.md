---
title: Send meter readings to Home Assistant
summary: Photograph an electricity, water or gas meter and the reading goes to a Home Assistant helper, with the dated photo kept in your library as proof.
related: [send-electricity-bills-to-home-assistant, put-bills-on-your-home-assistant-calendar]
---

Home Assistant reads smart meters, but an older meter with a dial or a plain digit counter needs extra hardware pointed at it. If you check the meter now and then anyway, a photo is enough: drop it into Meter readings and Avenvail reads which meter it is, electricity, water or gas, and the number on it, and sets that meter's number helper in Home Assistant.

Every photo stays in your library as a record. It's renamed after the meter and the day, such as *electricity meter 2027-01-15*, and the reading is saved in a **Meter reading** field. When a bill is estimated or a reading is disputed, the photo with the number on it is one search away, and Files sorted by **Meter reading** shows how use went up over time.

A photo AI can't read clearly, or of a meter that isn't electricity, water or gas, changes nothing in Home Assistant and is tagged *Check reading*, so you can look at it yourself.

## Make it yours

- Use fewer meters: delete the **Set a Home Assistant value** steps for meters you don't have. A photo of one of those then ends at **Switch**.
- Feed the energy dashboard: in Home Assistant, add a template sensor with `state_class: total_increasing` and the right unit that reads the helper. The energy dashboard takes sensors, not helpers.
- Get told about big jumps: add a **Read Home Assistant state** step before the helper is set and a **Condition** that compares the new reading with the old one.
- Read the meter's serial number too: add a value to **AI extract**, which helps when you have two meters of a kind.

## Set it up

- In Home Assistant, add a **Number** helper for each meter, such as `input_number.electricity_meter`. Set its maximum above your meter's reading, such as 999999, its step to 0.001, and its display mode to an input field, then put the entity ids in the template's helper settings.
- Take the photo straight on, close enough that the digits fill most of it. The AI connection's model must read images, such as a vision model in Ollama or any of the hosted ones.
- The Home Assistant connection needs a long-lived access token. The [Home Assistant connection docs](https://docs.avenvail.dev/connections/home-assistant) show how to make one.
